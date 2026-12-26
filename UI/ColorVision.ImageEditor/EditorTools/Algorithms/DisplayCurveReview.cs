using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Row = System.Collections.Generic.IReadOnlyDictionary<string, System.Text.Json.JsonElement>;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

internal sealed class DisplayCurveReview(CurveSource source, IAlgorithmParameters parameters, AlgorithmImageFormat format, bool calibrated)
{
    private static readonly CurveColor[] Colors = [CurveColor.Red, CurveColor.Green, CurveColor.Blue];
    private static readonly string[] Channels = ["R", "G", "B"];

    private string SfrSignal => calibrated ? DisplayText.Get("校正亮度 Y (cd/m²)") :
        parameters is FieldSfrParameters p ? $"{(format.Channels() == 1 ? DisplayText.Get("原图灰度") : "BGR"[p.Channel].ToString())} · γ {p.DecodeExponent:G}" : "";

    internal string Hint => parameters switch
    {
        FieldSfrParameters => SfrSignal + "   ·   " + DisplayText.Get("双击分区行或按 Enter 查看 SFR 曲线和 MTF50。"),
        RgbCrossRegistrationParameters => DisplayText.Get("双击点位或采样行，查看十字臂的 RGB 曲线和边缘。"),
        _ => DisplayText.Get("双击测量行或通道行，查看白框两侧的 RGB 曲线和线心。")
    };

    internal void AttachSummary(Window owner, AlgorithmResult result, DataTable summary, DataGrid grid)
    {
        int offset = summary.Rows.Count;
        if (parameters is WhiteFrameChromaticAberrationParameters)
        {
            var metrics = result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements).ToArray();
            MeasurementCurveWindow.Attach<DataRowView>(grid, Hint, row =>
                OpenWhiteFrame(owner, result, metrics[summary.Rows.IndexOf(row.Row)].Name.Contains('右')));
            return;
        }

        bool sfr = parameters is FieldSfrParameters;
        var points = result.GetArtifact<AlgorithmTableArtifact>(sfr ? "field-sfr" : "RGB-cross-separation")!;
        foreach (var row in points.Rows)
        {
            var value = row[sfr ? "mtf50_cyclesPerPixel" : "maximumEdgeSeparation_px"];
            string label = sfr ? $"P{row["cell"].GetInt32() + 1}   MTF50" : $"{row["point"]}   {DisplayText.Get("十字边缘最大 RGB 分离")}";
            summary.Rows.Add(label, value.ValueKind == JsonValueKind.Number ? value.GetDouble().ToString("G8") : "—", sfr ? "cycles/pixel" : "px");
        }
        MeasurementCurveWindow.Attach<DataRowView>(grid, Hint, row =>
        {
            int index = summary.Rows.IndexOf(row.Row) - offset;
            if (index >= 0) Open(owner, result, points, points.Rows[index]);
        });
    }

    internal void AttachTable(Window owner, AlgorithmResult result, AlgorithmTableArtifact artifact, DataTable table, DataGrid grid)
    {
        if (artifact.Name is not ("field-sfr" or "sfr-curves" or "RGB-cross-separation" or "RGB-cross-profile-quality" or "白框通道位置")) return;
        MeasurementCurveWindow.Attach<DataRowView>(grid, Hint, row => Open(owner, result, artifact, artifact.Rows[table.Rows.IndexOf(row.Row)]));
    }

    private void Open(Window owner, AlgorithmResult result, AlgorithmTableArtifact artifact, Row row)
    {
        if (parameters is FieldSfrParameters)
        {
            int cell = row["cell"].GetInt32();
            MeasurementCurveWindow.Open(owner, source, $"sfr-{cell}", $"P{cell + 1} · {DisplayText.Get("视场清晰度")}", [], -1,
                (_, _) => Task.FromResult(FieldSfr(result, cell)));
        }
        else if (parameters is RgbCrossRegistrationParameters cross)
            OpenCross(owner, result, cross, row["point"].GetString()!, artifact.Name == "RGB-cross-profile-quality" ? row : null);
        else OpenWhiteFrame(owner, result, false);
    }

    // Field SFR already supplies full precision samples. The displayed DataTable has rounded strings.
    private MeasurementCurve FieldSfr(AlgorithmResult result, int cell)
    {
        var row = result.GetArtifact<AlgorithmTableArtifact>("field-sfr")!.Rows.Single(r => r["cell"].GetInt32() == cell);
        if (!row["valid"].GetBoolean()) throw new InvalidOperationException($"{DisplayText.Get("无效斜边分区")} · {row["reason"]}");
        var samples = result.GetArtifact<AlgorithmTableArtifact>("sfr-curves")!.Rows.Where(r => r["cell"].GetInt32() == cell).ToArray();
        var guides = new List<CurveGuide> { new(0.5, CurveColor.Reference, "MTF = 0.5", Horizontal: true) };
        string value = DisplayText.Get("Nyquist 范围内未达到 MTF50");
        CurvePoints[] points = [];
        if (row["mtf50_cyclesPerPixel"] is { ValueKind: JsonValueKind.Number } crossing)
        {
            double x = crossing.GetDouble();
            value = $"MTF50   {x:F6} cy/px";
            guides.Add(new(x, CurveColor.High));
            points = [new("MTF50", [new(x, 0.5)], CurveColor.High)];
        }
        return new(value, $"{SfrSignal}    ·    X = {row["centerX_px"].GetDouble():G7}    Y = {row["centerY_px"].GetDouble():G7}    ·    RMS  {row["edgeFitRms_px"].GetDouble():G6} px",
            DisplayText.Get("空间频率 (cycles/pixel)"), DisplayText.Get("MTF · 相对响应"), samples.Select(r => r["cyclesPerPixel"].GetDouble()).ToArray(),
            [new("MTF", samples.Select(r => r["mtf"].GetDouble()).ToArray())], guides.ToArray(), points);
    }

    private void OpenWhiteFrame(Window owner, AlgorithmResult result, bool right)
    {
        var frame = AlgorithmJson.Deserialize<WhiteFrameChromaticAberrationResult>(result.GetArtifact<AlgorithmStructuredDataArtifact>("white-frame-chromatic-aberration")!.Data);
        MeasurementCurveWindow.Open(owner, source, "frame", DisplayText.Get("白框横向色差"), [DisplayText.Get("左"), DisplayText.Get("右")], right ? 1 : 0,
            (index, token) => WhiteFrameAsync(frame, index == 1, token));
    }

    private async Task<MeasurementCurve> WhiteFrameAsync(WhiteFrameChromaticAberrationResult frame, bool right, CancellationToken token)
    {
        double[] centers = new[] { frame.Red, frame.Green, frame.Blue }.Select(c => right ? c.RightPx : c.LeftPx).ToArray();
        int margin = Math.Max(16, frame.ImageWidth / 32);
        int x = Math.Max(0, (int)Math.Floor(centers.Min()) - margin);
        int end = Math.Min(frame.ImageWidth, (int)Math.Ceiling(centers.Max()) + margin + 1);
        var bounds = new Int32Rect(x, frame.SampleTop, end - x, frame.SampleBottom - frame.SampleTop + 1);
        using var band = ReadRegion(bounds);
        var rgb = await Task.Run(() => DisplayMetrologyProvider.ReadWhiteFrameBand(band, frame, (WhiteFrameChromaticAberrationParameters)parameters, token), token);
        string detail = DisplayText.Get(frame.UsedBandProfile ? "采样带均值与估计线心" : "采样带均值与测量轴上的线心") +
            $"   ·   Y = {frame.AxisY:G7}    [{frame.SampleTop}, {frame.SampleBottom}]";
        var lines = Channels.Select((name, i) => new CurveLine($"{name}   {centers[i]:F3} px", rgb[i], Colors[i])).ToArray();
        return new($"R–B   {(right ? frame.RightSeparationPx : frame.LeftSeparationPx):F4} px", detail,
            DisplayText.Get("原图列号 X (px)"), DisplayText.Get("平均灰度"), Axis(x, end - x), lines,
            centers.Select((position, i) => new CurveGuide(position, Colors[i])).ToArray());
    }

    private sealed record CrossScan(bool HorizontalArm, bool Negative, int Position)
    {
        internal static CrossScan From(Row row) => new(row["arm"].GetString() == "horizontal", row["side"].GetString() == "negative", row["samplePosition_px"].GetInt32());
        public override string ToString()
        {
            string side = HorizontalArm ? Negative ? "左" : "右" : Negative ? "上" : "下";
            return $"{DisplayText.Get(side)}   ·   {(HorizontalArm ? "X" : "Y")} = {Position} px";
        }
    }

    private void OpenCross(Window owner, AlgorithmResult result, RgbCrossRegistrationParameters cross, string point, Row? selected)
    {
        var row = result.GetArtifact<AlgorithmTableArtifact>("RGB-cross-separation")!.Rows.Single(r => r["point"].GetString() == point);
        var scans = result.GetArtifact<AlgorithmTableArtifact>("RGB-cross-profile-quality")!.Rows
            .Where(r => r["point"].GetString() == point).GroupBy(CrossScan.From).ToArray();
        int index = selected == null ? Array.FindIndex(scans, scan => scan.Count(r => r["firstEdge_px"].ValueKind == JsonValueKind.Number) == 3)
            : Array.FindIndex(scans, scan => scan.Key == CrossScan.From(selected));
        MeasurementCurveWindow.Open(owner, source, point, $"{point} · {DisplayText.Get("十字 RGB 分离")}",
            scans.Select(s => s.Key.ToString()).ToArray(), Math.Max(0, index), (i, token) =>
            {
                if (scans.Length == 0) throw new InvalidOperationException($"{DisplayText.Get("没有可用的采样线")} · {row["reason"]}");
                return CrossAsync(cross, row, scans[i], token);
            });
    }

    private async Task<MeasurementCurve> CrossAsync(RgbCrossRegistrationParameters cross, Row point, IGrouping<CrossScan, Row> scan, CancellationToken token)
    {
        bool alongY = scan.Key.HorizontalArm;
        int start = point[alongY ? "roiY_px" : "roiX_px"].GetInt32();
        int length = point[alongY ? "roiHeight_px" : "roiWidth_px"].GetInt32();
        var bounds = alongY ? new Int32Rect(scan.Key.Position, start, 1, length) : new Int32Rect(start, scan.Key.Position, length, 1);
        using var line = ReadRegion(bounds);
        var profiles = await Task.Run(() => Channels.Select((_, i) => DisplayMetrologyProvider.ReadCrossProfile(line, 2 - i, cross, token)).ToArray(), token);
        var curves = new List<CurveLine>();
        var points = new List<CurvePoints>();
        for (int i = 0; i < Channels.Length; i++)
        {
            string name = Channels[i];
            var row = scan.FirstOrDefault(r => r["channel"].GetString() == name);
            var (samples, level) = profiles[i];
            string label = $"{name}   {row?["status"].GetString() ?? "—"}";
            if (row != null && row["firstEdge_px"].ValueKind == JsonValueKind.Number && row["lastEdge_px"].ValueKind == JsonValueKind.Number)
            {
                double first = row["firstEdge_px"].GetDouble(), last = row["lastEdge_px"].GetDouble();
                label = $"{name}   {first:F3} – {last:F3} px";
                points.Add(new("", [new(first, level), new(last, level)], Colors[i]));
            }
            curves.Add(new(label, samples, Colors[i]));
        }
        // A thin cross can occupy only a few pixels of a full sensor row. Reset restores the whole line.
        (double, double)? range = null;
        if (points.Count > 0)
        {
            double left = points.Min(group => group.Positions[0].X), right = points.Max(group => group.Positions[1].X);
            double margin = Math.Max(8, right - left);
            if (right - left + 2 * margin < length) range = (Math.Max(start, left - margin), Math.Min(start + length - 1, right + margin));
        }
        return new($"{DisplayText.Get("阈值")}   {cross.TargetThreshold:P1}", scan.Key + "   ·   " + DisplayText.Get("圆点标出单线边缘，汇总使用有效边缘的中位数。"),
            DisplayText.Get(alongY ? "原图行号 Y (px)" : "原图列号 X (px)"), DisplayText.Get("归一化信号"), Axis(start, length),
            curves.ToArray(), [], points.ToArray(), InitialRange: range);
    }

    private AlgorithmImageBuffer ReadRegion(Int32Rect bounds)
    {
        var frame = ImageAlgorithmInputFactory.AcquireCurrentFrame(source.Image, bounds);
        if (frame.Revision == source.Scope.SourceRevision) return frame.Image;
        frame.Image.Dispose();
        throw new InvalidOperationException(DisplayText.Get("原图已切换或发生变化，请重新测量后查看曲线。"));
    }

    private static double[] Axis(int start, int length) => Enumerable.Range(start, length).Select(v => (double)v).ToArray();
}
