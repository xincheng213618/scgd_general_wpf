using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

// Only the source identity and the measurement domain travel with the result. Read the
// selected point from that exact document, without holding a frame or persisting samples.
internal sealed class PointProfileReview(CurveSource source, AlgorithmPixelRoi? region, AlgorithmImageFormat format, bool calibrated)
{
    internal string SignalLabel => DisplayText.Get(calibrated ? "校正亮度 Y (cd/m²)" :
        format.Channels() == 1 ? "灰度（归一化）" : "G 通道（归一化）");

    internal string Hint(bool lines) => SignalLabel + "   ·   " + DisplayText.Get(lines
        ? "双击点位行查看主像和重影的位置与曲线。" : "双击点位行查看该方块的四方向曲线。");

    internal void Attach(Window owner, DataGrid grid, DataTable table, TrailingWidthMeasurement measurement, int firstPointRow)
    {
        MeasurementCurveWindow.Attach<DataRowView>(grid, Hint(false), row =>
        {
            // Use the original row index after sorting the displayed grid.
            int index = table.Rows.IndexOf(row.Row) - firstPointRow;
            if ((uint)index >= (uint)measurement.Blocks.Length) return;
            var block = measurement.Blocks[index];
            if (block.MaxPx == null)
            {
                MessageBox.Show(owner, DisplayText.Get("该方块没有完整的四边测量结果，请重新测量。"), owner.Title);
                return;
            }
            foreach (Window child in owner.OwnedWindows)
            {
                if (child is not TrailingWidthProfileWindow profile || profile.PointNumber != block.Point) continue;
                if (profile.WindowState == WindowState.Minimized) profile.WindowState = WindowState.Normal;
                profile.Activate();
                return;
            }
            new TrailingWidthProfileWindow(this, measurement, index) { Owner = owner }.Show();
        });
    }

    internal void Attach(Window owner, DataGrid grid, DataTable table, LineGhostMeasurement measurement)
    {
        MeasurementCurveWindow.Attach<DataRowView>(grid, Hint(true), row =>
        {
            int index = table.Rows.IndexOf(row.Row);
            if ((uint)index >= (uint)measurement.Points.Length) return;
            var point = measurement.Points[index];
            bool vertical = measurement.Direction == LineGhostDirection.Vertical;
            var title = $"P{point.Point} · {DisplayText.Get("五点重影检测（线图）")} · {DisplayText.Get(vertical ? "竖线图（测 X）" : "横线图（测 Y）")}";
            MeasurementCurveWindow.Open(owner, source, $"line-{point.Point}", title, [], -1,
                (_, token) => ReadLineAsync(point, vertical, token));
        });
    }

    internal async Task<MeasurementCurve> ReadLineAsync(LineGhostPoint point, bool vertical, CancellationToken token)
    {
        var bounds = vertical ? new Int32Rect(point.X, point.SampleStart, point.Width, point.SampleLength)
            : new Int32Rect(point.SampleStart, point.Y, point.SampleLength, point.Height);
        var (x, signal) = await ReadStripAsync(bounds, strip => DisplayMetrologyProvider.ReadLineProfile(strip, point, vertical, calibrated, token), token);
        var guides = new List<CurveGuide>();
        var marks = new List<CurvePoints>();
        Mark("主像", point.Primary, CurveColor.High);
        string detail = DisplayText.Get("未分辨出稳定重影，仅标记主像。");
        if (point.DistancePx > 0)
        {
            Mark("重影", point.Ghost, CurveColor.Low);
            string side = vertical ? point.Ghost < point.Primary ? "左" : "右" : point.Ghost < point.Primary ? "上" : "下";
            detail = DisplayText.Format($"重影在主像{DisplayText.Get(side)}侧，{point.SeparatedBands}/5 个采样带支持。") + "  " +
                DisplayText.Get("标线为拟合位置，重叠时实测曲线可能只有一个峰。");
        }
        return new($"{DisplayText.Get("重影间距")}   {point.DistancePx:0.###} px", detail,
            DisplayText.Get(vertical ? "原图列号 X (px)" : "原图行号 Y (px)"), SignalLabel, x,
            [new(DisplayText.Get("五带对齐均值"), signal)], guides.ToArray(), marks.ToArray());

        void Mark(string name, double position, CurveColor color)
        {
            guides.Add(new(position, color, $"{DisplayText.Get(name)}   {(vertical ? "X" : "Y")} = {position:F3} px"));
            marks.Add(new("", [new(position, signal[Array.BinarySearch(x, position)])], color));
        }
    }

    internal async Task<(TrailingAxis Horizontal, TrailingAxis Vertical)> ReadAsync(TrailingWidthMeasurement measurement, int index, CancellationToken token)
    {
        var strips = DisplayMetrologyProvider.TrailingReviewStrips(measurement, index, region);
        return (await ReadAxis(strips.Horizontal, false), await ReadAxis(strips.Vertical, true));

        async Task<TrailingAxis> ReadAxis(OpenCvSharp.Rect r, bool vertical)
        {
            var samples = await ReadStripAsync(new(r.X, r.Y, r.Width, r.Height),
                strip => DisplayMetrologyProvider.ReadTrailingStrip(strip, vertical, calibrated, token), token);
            return new(vertical ? r.Top : r.Left, samples);
        }
    }

    private async Task<T> ReadStripAsync<T>(Int32Rect bounds, Func<AlgorithmImageBuffer, T> sample, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        source.Check();
        AlgorithmImageBuffer buffer;
        long revision;
        if (calibrated)
        {
            var input = await ImageAlgorithmInputFactory.TryAcquireLuminanceRegionAsync(source.Image, bounds, token)
                ?? throw new InvalidOperationException(DisplayText.Get("无法读取本次测量的校正亮度 Y，请重新加载原图。"));
            buffer = input.Image;
            if (!long.TryParse(input.SourceRevision, NumberStyles.Integer, CultureInfo.InvariantCulture, out revision)) revision = -1;
        }
        else (buffer, revision) = ImageAlgorithmInputFactory.AcquireCurrentFrame(source.Image, bounds);
        using (buffer)
        {
            if (revision != source.Scope.SourceRevision || buffer.Format != format)
                throw new InvalidOperationException(DisplayText.Get("原图已切换或发生变化，请重新测量后查看曲线。"));
            var samples = await Task.Run(() => sample(buffer), token);
            token.ThrowIfCancellationRequested();
            source.Check();
            return samples;
        }
    }
}

internal sealed record TrailingAxis(int First, double[] Samples);
