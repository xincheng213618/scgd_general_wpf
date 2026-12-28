using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.Distortion2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Recipe;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Process.Distortion;

internal static class DistortionBatchResults
{
    internal static bool Apply(IProcessExecutionContext ctx, DistortionViewTestResult target, DistortionRecipeConfig recipe,
        string showConfig, string? ratioUnit, string ratioSuffix)
    {
        int batchId = ctx.Batch.Id;
        var masters = ctx.ReadMasterResults()
            .Where(master => master.ImgFileType == ViewResultAlgType.Distortion && master.version == "2.0").ToList();
        if (masters.Count == 0)
            throw new InvalidDataException($"批次 {batchId} 没有可判定的畸变 2.0 记录。");

        foreach (var master in masters)
        {
            if (master.ResultCode is int code && code != 0)
                throw new InvalidDataException($"畸变结果 ID {master.Id} 执行失败，ResultCode={code}。{master.Result}");
        }

        bool allPassed = true;
        foreach (var master in masters)
        {
            var details = ctx.TryReadDetails(DeatilCommonDao.Instance, master.Id)
                ?? throw new InvalidDataException($"无法读取畸变结果 ID {master.Id} 的数据库明细。");
            if (details.Count != 1)
                throw new InvalidDataException($"畸变结果 ID {master.Id} 需要一条数据库明细，实际 {details.Count} 条。");

            try
            {
                ApplyRecord(details[0], target, recipe, showConfig, ratioUnit, ratioSuffix);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new InvalidDataException($"畸变结果 ID {master.Id} 明细 {details[0].Id}：{error.Message}", error);
            }

            allPassed &= GetItems(target).All(item => item.TestResult);
        }
        return allPassed;
    }

    // Avoid materializing the detector's raw JSON, candidates and duplicate point sets.
    private sealed class Measurement
    {
        [JsonProperty("TV_distortion")] public TvMetrics? Tv { get; set; }
        [JsonProperty("Point9_distortion")] public NinePointMetrics? Point9 { get; set; }
        [JsonProperty("Optic_Distortion")] public OpticalMetrics? Optic { get; set; }
        public AnalysisDetails? Analysis { get; set; }
        public GridShape? GridDistortion { get; set; }
    }

    // Keep scalar tokens to distinguish missing measurements, invalid values and measured zero.
    private sealed class TvMetrics
    {
        public JToken? HorizontalRatio { get; set; }
        public JToken? VerticalRatio { get; set; }
        public List<TvPoint?>? FinalPoints { get; set; }
    }

    private sealed class TvPoint
    {
        public JToken? Id { get; set; }
        public JToken? X { get; set; }
        public JToken? Y { get; set; }
    }

    private sealed class NinePointMetrics
    {
        public JToken? TopRatio { get; set; }
        public JToken? BottomRatio { get; set; }
        public JToken? LeftRatio { get; set; }
        public JToken? RightRatio { get; set; }
        public JToken? KeyStoneHoriRatio { get; set; }
        public JToken? KeyStoneVercRatio { get; set; }
    }

    private sealed class OpticalMetrics
    {
        public JToken? OpticRatio { get; set; }
    }

    private sealed class GridShape
    {
        public JToken? ExpectedRows { get; set; }
        public JToken? ExpectedCols { get; set; }
        public JToken? Metrics { get; set; }
    }

    private sealed class AnalysisDetails
    {
        public GeometryDetails? Geometry { get; set; }
        public JToken? Optical { get; set; }
    }

    private sealed class GeometryDetails : DistortionGeometry
    {
        public JToken? TopTiltDegrees { get; set; }
        public JToken? BottomTiltDegrees { get; set; }
        public JToken? LeftTiltDegrees { get; set; }
        public JToken? RightTiltDegrees { get; set; }
    }

    private static double ReadNumber(JToken? token) => token?.Type switch
    {
        JTokenType.Integer or JTokenType.Float => token.Value<double>(),
        JTokenType.String when double.TryParse(token.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out double value) => value,
        _ => double.NaN,
    };

    private static double? OptionalNumber(JToken? token)
    {
        double value = ReadNumber(token);
        return double.IsFinite(value) ? value : null;
    }

    private static Dictionary<int, double?> ReadRadialPercent(JToken? optical)
    {
        Dictionary<int, double?> values = [];
        // IsAvailable controls OpticDistortion. D is a non-judged per-point estimate.
        if (optical is not JObject fit || fit["Samples"] is not JArray samples) return values;

        // Samples omit the center and need not be in TV point order.
        foreach (var sample in samples.OfType<JObject>())
        {
            if (!int.TryParse(sample["PointId"]?.ToString(), out int id)) continue;
            if (!values.TryAdd(id, OptionalNumber(sample["RadialPercent"]))) values[id] = null;
        }
        return values;
    }

    private static void ReadTvPoints(Measurement measurement, DistortionViewTestResult target)
    {
        // Separate Point9 or optical records in this batch do not replace the TV measurement.
        if (measurement.Tv == null) return;
        target.Points.Clear();
        target.GridRows = target.GridColumns = 0;
        if (measurement.Tv.FinalPoints is not { Count: > 0 } points) return;

        if (measurement.GridDistortion is { } grid && grid.ExpectedRows?.Type == JTokenType.Integer
            && grid.ExpectedCols?.Type == JTokenType.Integer && int.TryParse(grid.ExpectedRows.ToString(), out int rows)
            && int.TryParse(grid.ExpectedCols.ToString(), out int cols) && rows is >= 3 and <= 15 && cols is >= 3 and <= 15
            && rows * cols == points.Count)
        {
            target.GridRows = rows;
            target.GridColumns = cols;
        }

        int columns = target.GridColumns > 0 ? target.GridColumns : points.Count == 9 ? 3 : 0;
        // The center is the radial reference. Only a complete odd grid has a unique center.
        int centerIndex = columns > 0 && points.Count % 2 == 1 ? points.Count / 2 : -1;
        var radial = ReadRadialPercent(measurement.Analysis?.Optical);
        target.Points.EnsureCapacity(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            var point = points[i];
            double x = ReadNumber(point?.X), y = ReadNumber(point?.Y);
            if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0)
            {
                // Skipping a missing point would shift all subsequent row and column indices.
                target.Points.Clear();
                target.GridRows = target.GridColumns = 0;
                return;
            }
            int id = int.TryParse(point?.Id?.ToString(), out int pointId) ? pointId : i;
            target.Points.Add(new()
            {
                Point = i + 1,
                Row = columns > 0 ? i / columns + 1 : null,
                Column = columns > 0 ? i % columns + 1 : null,
                X = x, Y = y,
                D = i == centerIndex ? 0d : radial.GetValueOrDefault(id)
            });
        }
    }

    private static void ReadEdges(Measurement source, DistortionViewTestResult target)
    {
        var spans = source.GridDistortion?.Metrics as JObject;
        var angles = source.Analysis?.Geometry;
        var ratios = source.Point9;
        // Keep raw, uncorrected measurements separate from the recipe's judged values.
        target.Top = Edge(spans?["TopWidth"], angles?.TopTiltDegrees, ratios?.TopRatio, target.Top);
        target.Bottom = Edge(spans?["BottomWidth"], angles?.BottomTiltDegrees, ratios?.BottomRatio, target.Bottom);
        target.Left = Edge(spans?["LeftHeight"], angles?.LeftTiltDegrees, ratios?.LeftRatio, target.Left);
        target.Right = Edge(spans?["RightHeight"], angles?.RightTiltDegrees, ratios?.RightRatio, target.Right);

        DistortionEdgeResult? Edge(JToken? length, JToken? angle, JToken? ratio, DistortionEdgeResult? previous)
        {
            if (source.Tv != null) previous = null;
            double? l = OptionalNumber(length) ?? previous?.Length;
            double? a = OptionalNumber(angle) ?? previous?.Angle;
            double? d = OptionalNumber(ratio) ?? previous?.Distortion;
            return l == null && a == null && d == null ? null : new() { Length = l, Angle = a, Distortion = d };
        }
    }

    private static void ApplyRecord(DetailCommonModel detailModel, DistortionViewTestResult target,
        DistortionRecipeConfig recipe, string showConfig, string? ratioUnit, string ratioSuffix)
    {
        string? path = JsonConvert.DeserializeObject<ResultFile>(detailModel.ResultJson)?.ResultFileName;
        if (!File.Exists(path))
            throw new InvalidDataException("结果文件缺失、无法读取或内容为空。");

        using var stream = File.OpenText(path);
        using var reader = new JsonTextReader(stream);
        var serializer = JsonSerializer.CreateDefault();
        serializer.CheckAdditionalContent = true;
        var source = serializer.Deserialize<Measurement>(reader)
            ?? throw new InvalidDataException("结果文件缺失、无法读取或内容为空。");
        ReadTvPoints(source, target);
        ReadEdges(source, target);

        // Validate this record on its own. A TV-only record cannot erase
        // earlier geometry, and earlier geometry cannot validate an empty record.
        var current = new DistortionTestResult();
        DistortionGeometryResultBuilder.Apply(source.Analysis?.Geometry, recipe, current, showConfig);
        bool hasMeasurements = current.MaximumTiltDegrees != null || current.MaximumEdgeLengthDifferencePercent != null;
        target.MaximumTiltDegrees = current.MaximumTiltDegrees ?? target.MaximumTiltDegrees;
        target.MaximumEdgeLengthDifferencePercent = current.MaximumEdgeLengthDifferencePercent ?? target.MaximumEdgeLengthDifferencePercent;
        if (source.Optic is { } optic)
            target.OpticDistortion = Build(optic.OpticRatio, "opticRatio", nameof(target.OpticDistortion), recipe.OpticDistortion) ?? target.OpticDistortion;

        if (source.Tv is { } tv)
        {
            var horizontal = Build(tv.HorizontalRatio, "horizontalRatio", nameof(target.HorizontalTVDistortion), recipe.HorizontalTVDistortion);
            var vertical = Build(tv.VerticalRatio, "verticalRatio", nameof(target.VerticalTVDistortion), recipe.VerticalTVDistortion);
            if ((horizontal == null) != (vertical == null))
                throw new InvalidDataException("TV 指标缺少水平或垂直实测值。");
            target.HorizontalTVDistortion = horizontal ?? target.HorizontalTVDistortion;
            target.VerticalTVDistortion = vertical ?? target.VerticalTVDistortion;
        }

        if (source.Point9 is { } point9)
        {
            target.DistortionTop = Build(point9.TopRatio, "topRatio", nameof(target.DistortionTop), recipe.DistortionTop) ?? target.DistortionTop;
            target.DistortionBottom = Build(point9.BottomRatio, "bottomRatio", nameof(target.DistortionBottom), recipe.DistortionBottom) ?? target.DistortionBottom;
            target.DistortionLeft = Build(point9.LeftRatio, "leftRatio", nameof(target.DistortionLeft), recipe.DistortionLeft) ?? target.DistortionLeft;
            target.DistortionRight = Build(point9.RightRatio, "rightRatio", nameof(target.DistortionRight), recipe.DistortionRight) ?? target.DistortionRight;
            target.KeystoneHoriz = Build(point9.KeyStoneHoriRatio, "keyStoneHoriRatio", nameof(target.KeystoneHoriz), recipe.KeystoneHoriz) ?? target.KeystoneHoriz;
            target.KeystoneVert = Build(point9.KeyStoneVercRatio, "keyStoneVercRatio", nameof(target.KeystoneVert), recipe.KeystoneVert) ?? target.KeystoneVert;
        }

        if (!hasMeasurements)
            throw new InvalidDataException("没有可判定的畸变实测值。");

        ObjectiveTestItem? Build(JToken? token, string field, string itemName, RecipeBase metricRecipe)
        {
            if (token == null) return null;

            double rawValue = ReadNumber(token);
            if (!double.IsFinite(rawValue))
                throw new InvalidDataException($"畸变实测字段 {field} 缺少有限数值。");

            double corrected = metricRecipe.Apply(rawValue);
            if (!double.IsFinite(corrected))
                throw new InvalidDataException($"畸变指标 {itemName} 修正后的数值无效。");
            hasMeasurements = true;
            return new ObjectiveTestItem
            {
                Name = itemName, Value = corrected, LowLimit = metricRecipe.Min, UpLimit = metricRecipe.Max,
                TestValue = corrected.ToString(showConfig) + ratioSuffix, Unit = ratioUnit!,
            };
        }
    }

    internal static IEnumerable<ObjectiveTestItem> GetItems(DistortionTestResult result)
    {
        ObjectiveTestItem?[] items =
        [
            result.HorizontalTVDistortion, result.VerticalTVDistortion, result.OpticDistortion,
            result.DistortionTop, result.DistortionBottom, result.DistortionLeft, result.DistortionRight,
            result.KeystoneHoriz, result.KeystoneVert, result.MaximumTiltDegrees, result.MaximumEdgeLengthDifferencePercent,
        ];
        return items.OfType<ObjectiveTestItem>();
    }

    internal static void Reject(IProcessExecutionContext context, string message)
    {
        context.Result.Result = false;
        context.Result.Msg = message;
        context.Result.ViewResultJson = string.Empty;
        context.ObjectiveTestResult.TotalResult = false;
    }
}
