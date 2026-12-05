#pragma warning disable CA1725

using ColorVision.Common.MVVM;using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Database;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.UI.Extension;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Templates.Jsons.Distortion2
{

    public class ViewHandleDistortion2 : IResultHandleBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ViewHandleDistortion2));
        private const string OverlayTag = "Engine.DistortionResult";
        private const string CsvHeader = "WriteTime,OpticDistortion_OpticRatio,OpticDistortion_T,OpticDistortion_Message," +
            "OpticDistortion_MaxErrPoint_X,OpticDistortion_MaxErrPoint_Y,Point9Distortion_TopRatio,Point9Distortion_BottomRatio," +
            "Point9Distortion_LeftRatio,Point9Distortion_RightRatio,Point9Distortion_KeyStoneHoriRatio,Point9Distortion_KeyStoneVercRatio," +
            "Point9Distortion_Message,TVDistortion_HorizontalRatio,TVDistortion_VerticalRatio,TVDistortion_Message";
        private sealed class RenderState { public long Generation; }
        private static readonly ConditionalWeakTable<ImageView, RenderState> RenderStates = new();

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.Distortion};
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "2.0") return false;
            return base.CanHandle1(result);
        }
        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            if (IsFailed(result))
                throw new InvalidDataException($"畸变结果 {result.Id} 执行失败，ResultCode={result.ResultCode}。");
            if (result.ViewResults is not { Count: 1 } rows || rows[0] is not Distortion2View { HistoryMetrics.HasRatios: true } detail)
                throw new InvalidDataException($"畸变结果 {result.Id} 缺少可导出的实测比值。");

            DistortionHistoryMetrics metrics = detail.HistoryMetrics!;
            DistortionReslut source = detail.DistortionReslut;
            DateTime writeTime = DateTime.Now;
            string line = string.Join(",", writeTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                CsvNumber(metrics.OpticRatio), GetOpticTText(detail), EscapeCsv(source.OpticDistortion?.Message),
                CsvNumber(metrics.MaxErrorX), CsvNumber(metrics.MaxErrorY),
                CsvNumber(metrics.Top), CsvNumber(metrics.Bottom), CsvNumber(metrics.Left), CsvNumber(metrics.Right),
                CsvNumber(metrics.KeystoneHorizontal), CsvNumber(metrics.KeystoneVertical), EscapeCsv(source.Point9Distortion?.Message),
                CsvNumber(metrics.HorizontalTv), CsvNumber(metrics.VerticalTv), EscapeCsv(source.TVDistortion?.Message));
            string fileName = $"{result.ResultType}_{writeTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.csv";
            AlgorithmSideDataFiles.AppendCsvRecords(selectedPath, fileName, CsvHeader, line + Environment.NewLine);
        }

        private static string CsvNumber(double? number) => number?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        private static bool IsFailed(ViewResultAlg result) => result.ResultCode is int code && code != 0;

        private static string EscapeCsv(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            {
                return $"\"{value.Replace("\"", "\"\"")}\"";
            }
            return value;
        }

        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (IsFailed(result))
            {
                if (result.ViewResults is not { Count: 0 }) result.ViewResults = [];
                UpdateResultFileCommands(ctx, result, null);
                return;
            }
            if (result.ViewResults is { Count: 1 } loaded && loaded[0] is Distortion2View { HistoryMetrics.HasRatios: true } cached)
            {
                UpdateResultFileCommands(ctx, result, cached.HistoryMetrics!.ResultPath);
                return;
            }

            result.ViewResults = null!;
            string? path = null;
            try
            {
                if (!result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var details) || details.Count != 1)
                    throw new InvalidDataException("畸变结果需要一条可读取的数据库明细。");

                path = JsonConvert.DeserializeObject<ResultFile>(details[0].ResultJson)?.ResultFileName;
                if (string.IsNullOrWhiteSpace(path))
                    throw new InvalidDataException("畸变明细缺少结果文件路径。");

                string raw = File.ReadAllText(path);
                DistortionReslut source = JsonConvert.DeserializeObject<DistortionReslut>(raw)
                    ?? throw new InvalidDataException("畸变结果文件没有测量内容。");
                var metrics = DistortionHistoryMetrics.Read(path, JObject.Parse(raw), source.Analysis?.Geometry);
                result.ViewResults = new ObservableCollection<IViewResult>
                {
                    new Distortion2View { Result = raw, DistortionReslut = source, HistoryMetrics = metrics },
                };
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                log.Warn($"畸变明细不可用：resultId={result.Id}, path={path}", error);
            }
            finally
            {
                UpdateResultFileCommands(ctx, result, path);
            }
        }

        private static void UpdateResultFileCommands(ViewResultContext? context, ViewResultAlg result, string? filePath)
        {
            if (context != null)
                result.SetResultFileCommands(filePath, string.Format(Properties.Resources.SelectResultSetFormat, "2.0"),
                    string.Format(Properties.Resources.OpenResultSetFormat, "2.0"));
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);
            log.Info(result.FilePath);

            List<string> header = new() { "Point9Distortion", "TVDistortion", "OpticDistortion" };
            List<string> bdHeader = new() { nameof(Distortion2View.Point9DisplayText), nameof(Distortion2View.TvDisplayText), nameof(Distortion2View.OpticDisplayText) };

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                for (int i = 0; i < header.Count; i++)
                    gridView.Columns.Add(new GridViewColumn() { Header = header[i], DisplayMemberBinding = new Binding(bdHeader[i]) });
            }
            ctx.ListView.ItemsSource = result.ViewResults;

            ctx.SideTextBox.Visibility = System.Windows.Visibility.Visible;
            ctx.SideTextBox.Text = BuildResultText(result);
            RenderState state = RenderStates.GetOrCreateValue(ctx.ImageView);
            _ = RenderWhenReadyAsync(ctx, result, state, ++state.Generation);
        }

        private static async Task RenderWhenReadyAsync(ViewResultContext ctx, ViewResultAlg result, RenderState state, long generation)
        {
            var rows = result.ViewResults;
            string path = result.FilePath;
            try
            {
                Task sourceReady = ctx.ImageView.ImageOpenCompletion;
                await sourceReady;
                if (state.Generation != generation || !ReferenceEquals(ctx.ListView.ItemsSource, rows) || result.FilePath != path
                    || !ReferenceEquals(ctx.ImageView.ImageOpenCompletion, sourceReady)) return;
                if (File.Exists(path) && !string.Equals(ctx.ImageView.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), path, StringComparison.OrdinalIgnoreCase)) return;
                var draw = ctx.ImageView.EditorContext.DrawEditorContext;
                BitmapSource? bitmap = ctx.ImageView.ViewBitmapSource as BitmapSource;
                AlgorithmResultOverlay.ClearTagged(draw, OverlayTag);
                foreach (Distortion2View item in rows.ToSpecificViewResults<Distortion2View>())
                {
                    var measured = item.DistortionReslut?.TVDistortion?.FinalPoints;
                    if (measured == null) continue;
                    (int gridRows, int gridColumns) = GetGridShape(item, measured.Count);
                    var points = measured.Select(point => new System.Windows.Point(point.X, point.Y)).ToArray();
                    bool Visible(System.Windows.Point point) => double.IsFinite(point.X) && double.IsFinite(point.Y) && point.X >= 0 && point.Y >= 0
                        && (bitmap == null || point.X < bitmap.PixelWidth && point.Y < bitmap.PixelHeight);
                    if (points.All(Visible)) GridDistortionOverlayRenderer.AppendLines(draw, points, gridRows, gridColumns, OverlayTag);
                    for (int index = 0; index < measured.Count; index++)
                    {
                        var point = measured[index];
                        if (!Visible(points[index])) continue;
                        AlgorithmResultOverlay.AddLabel(draw, points[index], $"P{index + 1}\nX:{point.X:F1}\nY:{point.Y:F1}", Brushes.Red, OverlayTag);
                    }
                }
            }
            catch (Exception ex) { log.Warn("畸变结果叠图失败。", ex); }
        }

        internal static (int Rows, int Columns) GetGridShape(Distortion2View item, int count)
        {
            if (!string.IsNullOrWhiteSpace(item.Result))
            {
                try
                {
                    JObject? grid = JObject.Parse(item.Result).GetValue("GridDistortion", StringComparison.OrdinalIgnoreCase) as JObject;
                    JToken? rows = grid?.GetValue("ExpectedRows", StringComparison.OrdinalIgnoreCase);
                    JToken? columns = grid?.GetValue("ExpectedCols", StringComparison.OrdinalIgnoreCase);
                    if (rows?.Type == JTokenType.Integer && columns?.Type == JTokenType.Integer
                        && long.TryParse(rows.ToString(), out long r) && long.TryParse(columns.ToString(), out long c)
                        && r is >= 3 and <= 15 && c is >= 3 and <= 15 && r * c == count)
                        return ((int)r, (int)c);
                }
                catch (JsonException) { }
            }
            // Legacy nine-point results have a known row-major layout; do not guess larger grids.
            return count == 9 ? (3, 3) : (0, 0);
        }

        internal static string BuildResultText(ViewResultAlg result)
        {
            var results = result.ViewResults?.ToSpecificViewResults<Distortion2View>();
            if (!IsFailed(result) && results?.Count > 0 && results[0].DistortionReslut != null)
            {
                DistortionReslut value = results[0].DistortionReslut;
                DistortionHistoryMetrics? measured = results[0].HistoryMetrics;
                StringBuilder text = new("畸变结果\n");
                string metricUnit = "";
                try
                {
                    if (JObject.Parse(results[0].Result ?? "{}").Value<string>("Units") == "percent") metricUnit = "%";
                }
                catch (JsonException) { }
                if (metricUnit.Length == 0) text.AppendLine("原始测量值，单位以原结果为准。");
                void Metric(string name, double? number, string? unit = null)
                {
                    if (number.HasValue && double.IsFinite(number.Value)) text.AppendLine($"{name}：{number.Value:F5} {unit ?? metricUnit}");
                }
                Metric("水平 TV", measured != null ? measured.HorizontalTv : value.TVDistortion?.HorizontalRatio);
                Metric("垂直 TV", measured != null ? measured.VerticalTv : value.TVDistortion?.VerticalRatio);
                Metric("光学畸变", measured != null ? measured.OpticRatio : value.OpticDistortion?.OpticRatio);
                Metric("上畸变", measured != null ? measured.Top : value.Point9Distortion?.TopRatio);
                Metric("下畸变", measured != null ? measured.Bottom : value.Point9Distortion?.BottomRatio);
                Metric("左畸变", measured != null ? measured.Left : value.Point9Distortion?.LeftRatio);
                Metric("右畸变", measured != null ? measured.Right : value.Point9Distortion?.RightRatio);
                Metric("水平梯形", measured != null ? measured.KeystoneHorizontal : value.Point9Distortion?.KeyStoneHoriRatio);
                Metric("垂直梯形", measured != null ? measured.KeystoneVertical : value.Point9Distortion?.KeyStoneVercRatio);
                Metric("最大倾角", value.Analysis?.Geometry?.MaximumTiltDegrees, "°");
                Metric("最大边长差", value.Analysis?.Geometry?.MaximumEdgeLengthDifferencePercent);
                if (!string.IsNullOrWhiteSpace(value.OpticDistortion?.Message)) text.AppendLine(value.OpticDistortion.Message);
                text.AppendLine("\n原始结果：");
                text.Append(string.IsNullOrWhiteSpace(results[0].Result) ? value.ToJsonN() : results[0].Result);
                return text.ToString();
            }
            return $"{result.ResultDesc}{Environment.NewLine}{result.AlgResultMasterModel?.Params}".Trim();
        }

        internal static string GetOpticTText(Distortion2View result)
        {
            if (result.HistoryMetrics is { } metrics) return CsvNumber(metrics.OpticT);
            if (result.DistortionReslut?.OpticDistortion == null) return string.Empty;
            if (!string.IsNullOrWhiteSpace(result.Result))
            {
                try
                {
                    JObject raw = JObject.Parse(result.Result);
                    if (raw.Value<string>("Algorithm") == "GridDistortionV2"
                        && raw["Optic_Distortion"] is JObject optic && optic.Property("t") == null)
                        return string.Empty;
                }
                catch (JsonException)
                {
                    // Preserve legacy exports when only the typed result is available.
                }
            }
            return result.DistortionReslut.OpticDistortion.T.ToString();
        }

    }

    internal sealed class DistortionHistoryMetrics
    {
        internal string ResultPath { get; private init; } = string.Empty;
        internal double? OpticRatio { get; private init; }
        internal double? OpticT { get; private init; }
        internal double? MaxErrorX { get; private init; }
        internal double? MaxErrorY { get; private init; }
        internal double? Top { get; private init; }
        internal double? Bottom { get; private init; }
        internal double? Left { get; private init; }
        internal double? Right { get; private init; }
        internal double? KeystoneHorizontal { get; private init; }
        internal double? KeystoneVertical { get; private init; }
        internal double? HorizontalTv { get; private init; }
        internal double? VerticalTv { get; private init; }
        internal string? Point9Text { get; private init; }
        internal string? TvText { get; private init; }
        internal string? OpticText { get; private init; }

        internal bool HasRatios => OpticRatio.HasValue || Top.HasValue || Bottom.HasValue || Left.HasValue || Right.HasValue
            || KeystoneHorizontal.HasValue || KeystoneVertical.HasValue || HorizontalTv.HasValue;

        internal static DistortionHistoryMetrics Read(string path, JObject document, DistortionGeometry? geometry)
        {
            var optic = document.GetValue("Optic_Distortion", StringComparison.OrdinalIgnoreCase) as JObject;
            var maxErrorPoint = optic?.GetValue("maxErrPoint", StringComparison.OrdinalIgnoreCase) as JObject;
            var point9 = document.GetValue("Point9_distortion", StringComparison.OrdinalIgnoreCase) as JObject;
            var tv = document.GetValue("TV_distortion", StringComparison.OrdinalIgnoreCase) as JObject;

            var metrics = new DistortionHistoryMetrics
            {
                ResultPath = path,
                OpticRatio = ReadMetric(optic, "opticRatio"),
                OpticT = ReadMetric(optic, "t"),
                MaxErrorX = ReadMetric(maxErrorPoint, "x"),
                MaxErrorY = ReadMetric(maxErrorPoint, "y"),
                Top = ReadMetric(point9, "topRatio"),
                Bottom = ReadMetric(point9, "bottomRatio"),
                Left = ReadMetric(point9, "leftRatio"),
                Right = ReadMetric(point9, "rightRatio"),
                KeystoneHorizontal = ReadMetric(point9, "keyStoneHoriRatio"),
                KeystoneVertical = ReadMetric(point9, "keyStoneVercRatio"),
                HorizontalTv = ReadMetric(tv, "horizontalRatio"),
                VerticalTv = ReadMetric(tv, "verticalRatio"),
                Point9Text = point9?.ToString(Formatting.None),
                TvText = tv?.ToString(Formatting.None),
                OpticText = optic?.ToString(Formatting.None),
            };
            if (metrics.HorizontalTv.HasValue != metrics.VerticalTv.HasValue)
                throw new InvalidDataException("TV 畸变缺少水平或垂直实测值。");

            double? tilt = geometry?.MaximumTiltDegrees;
            double? edge = geometry?.MaximumEdgeLengthDifferencePercent;
            if ((tilt is double tiltValue && (!double.IsFinite(tiltValue) || tiltValue < 0 || tiltValue > 90))
                || (edge is double edgeValue && (!double.IsFinite(edgeValue) || edgeValue < 0)))
                throw new InvalidDataException("畸变结果包含无效的四角几何实测值。");
            if (!metrics.HasRatios && !tilt.HasValue && !edge.HasValue)
                throw new InvalidDataException("畸变结果缺少可显示的实测值。");

            return metrics;
        }

        private static double? ReadMetric(JObject? group, string name)
        {
            JToken? token = group?.GetValue(name, StringComparison.OrdinalIgnoreCase);
            if (token == null) return null;

            double value = token.Type switch
            {
                JTokenType.Integer or JTokenType.Float => token.Value<double>(),
                JTokenType.String when double.TryParse(token.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out double number) => number,
                _ => double.NaN,
            };
            if (!double.IsFinite(value))
                throw new InvalidDataException($"畸变字段 {name} 缺少有限的实测数值。");
            return value;
        }
    }
}
