using FlowEngineLib;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.MTF.MTFHV048;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.Uniformity;
using ProjectARVRPro.Process.W255;
using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace ProjectARVRPro.Exports.Sz;

internal static class SzCsvProjector
{
    private const int WhiteReportPointCount = 9;

    internal static bool RequiresFlowPayload(ProjectARVRReuslt result) =>
        LuxMtfCsvProjection.IsSnapshotSource(result) || IsChessboardSnapshotSource(result);

    private static bool IsChessboardSnapshotSource(ProjectARVRReuslt result) => result.FlowStatus == FlowStatus.Completed
        && result.ProcessTypeFullName is "ProjectARVRPro.Process.Chessboard.ChessboardProcess" or "ProjectARVRPro.Process.Chessboard.ChessboardDynamicProcess";

    internal static IReadOnlyList<ObjectiveTestCsvRow> CollectRows(ObjectiveTestResult result, IReadOnlyList<ProjectARVRReuslt>? flowResults,
        UniformityDisplayFormat luminanceUniformityFormat)
    {
        ArgumentNullException.ThrowIfNull(result);
        var rows = new List<ObjectiveTestCsvRow>();
        var chessboards = ReadChessboardSnapshots(flowResults);
        var mtfSnapshots = LuxMtfCsvProjection.ReadSnapshots(flowResults);
        var fixedAxisScreens = LuxCsvProjector.ReadFixedAxisScreens(flowResults);
        object? white = KeyedTestResultDictionary.TryGetValue(result.LuminanceChromaticityTestResults, "White", out var keyedWhite)
            ? keyedWhite : result.W255TestResult;
        object? fov = (object?)FieldOfViewCompatibility.FindKeyedWhite(result) ?? result.W51TestResult;
        CollectFov(fov, result.W255TestResult, "W255", rows);
        if (white != null)
            CollectWhite(white, luminanceUniformityFormat, rows);

        foreach (var chessboard in chessboards)
            CollectChessboard(chessboard.Key, chessboard.Value.Result, chessboard.Value.Config, rows);

        foreach (PropertyInfo property in typeof(ObjectiveTestResult).GetProperties())
        {
            if (property.Name is nameof(ObjectiveTestResult.W255TestResult) or nameof(ObjectiveTestResult.W51TestResult))
                continue;
            if (property.Name == nameof(ObjectiveTestResult.BlackTestResult)
                && KeyedTestResultDictionary.HasValue(result.BlackTestResults, BlackProcessConfig.DefaultKey))
                continue;
            if (property.Name == nameof(ObjectiveTestResult.ChessboardTestResult)
                && (chessboards.ContainsKey("Chessboard") || KeyedTestResultDictionary.TryGetValue(result.ChessboardTestResults, "Chessboard", out _)))
                continue;
            if (property.Name == nameof(ObjectiveTestResult.DemuraTestResults))
                continue; // File payloads are not measurement rows.
            if (property.Name is nameof(ObjectiveTestResult.StrayLightTestResults) or nameof(ObjectiveTestResult.MTFHV0478_5TestResults)
                or nameof(ObjectiveTestResult.CustomMTFTestResults))
                continue; // SZ exports these results explicitly.

            object? value = property.GetValue(result);
            if (value == null || property.PropertyType.IsValueType || value is string)
                continue;
            string screen = property.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName ?? property.Name;
            if (value is IDictionary dictionary)
            {
                foreach (var (key, source) in ObjectiveTestCsvRowCollector.EnumerateScreens(result, dictionary, fixedAxisScreens))
                {
                    if (property.Name == nameof(ObjectiveTestResult.ChessboardTestResults) && chessboards.ContainsKey(key.Trim()))
                        continue;
                    if (property.Name == nameof(ObjectiveTestResult.LuminanceChromaticityTestResults) && KeyedTestResultDictionary.IsKey(key, "White"))
                        continue;
                    if (property.Name == nameof(ObjectiveTestResult.FieldOfViewTestResults))
                    {
                        if (!ReferenceEquals(source, fov))
                            CollectFov(source, null, key, rows);
                        continue;
                    }

                    // Snapshot keys identify the process output even when the report aliases its screen name.
                    LuxMtfCsvSnapshot? snapshot = mtfSnapshots.GetValueOrDefault((typeof(MTFHV058TestResult), key.Trim(), 0));
                    AddObject(source, MapScreen(key), rows, snapshot);
                }
            }
            else if (value is IList list)
            {
                for (int index = 0; index < list.Count; index++)
                {
                    object? item = list[index];
                    bool is048 = item is MTFHV048TestResult;
                    string outputKey = is048 ? "MTF" : $"{screen}{index + 1}";
                    Type resultType = is048 ? typeof(MTFHV048TestResult) : typeof(MTFHV058TestResult);
                    LuxMtfCsvSnapshot? snapshot = mtfSnapshots.GetValueOrDefault((resultType, null, index + 1));
                    AddObject(item, outputKey, rows, snapshot);
                }
            }
            else
            {
                AddObject(value, value is OpticCenterTestResult center ? center.GetOutputKey() : screen, rows, null);
            }
        }
        if (result.StrayLightTestResults is { } strayLightResults)
            foreach (var (key, value) in strayLightResults)
                rows.AddRange(ObjectiveTestCsvRowCollector.FromObject(new[] { value }, key));
        if (result.MTFHV0478_5TestResults is { } mtfResults)
            foreach (var (key, value) in mtfResults)
                rows.AddRange(ObjectiveTestCsvRowCollector.FromObject(value, key));
        ObjectiveTestResultCsvExporter.AddCustomMtfRows(result, rows);
        return rows;
    }

    private static Dictionary<string, (JObject Result, JObject Config)> ReadChessboardSnapshots(IReadOnlyList<ProjectARVRReuslt>? results)
    {
        var snapshots = new Dictionary<string, (JObject, JObject)>(StringComparer.OrdinalIgnoreCase);
        if (results == null) return snapshots;
        foreach (var result in results.OrderBy(result => result.Id))
        {
            if (!IsChessboardSnapshotSource(result) || string.IsNullOrWhiteSpace(result.ViewResultJson))
                continue;
            try
            {
                var root = JObject.Parse(result.ViewResultJson);
                var data = root["ChessboardViewTestResult"] as JObject ?? root;
                if (data["PoixyuvDatas"] is not JArray { Count: > 0 }) continue;
                var config = string.IsNullOrWhiteSpace(result.ProcessConfigJson) ? new JObject() : JObject.Parse(result.ProcessConfigJson);
                string key = KeyedTestResultDictionary.NormalizeKey(config.Value<string>("Key") ?? config.Value<string>("Name"), "Chessboard");
                snapshots[key] = (data, config);
            }
            catch (JsonException) { /* Older aggregate results remain available below. */ }
        }
        return snapshots;
    }

    private static void CollectChessboard(string key, JObject result, JObject config, List<ObjectiveTestCsvRow> rows)
    {
        var points = (JArray)result["PoixyuvDatas"]!;
        string screen = key == "Chessboard" ? points.Count switch
        {
            16 => "Chessborad_4x4", 25 => "Chessborad_5x5", 35 or 36 => "Chessborad_6x6", _ => key
        } : key;
        var measurements = new List<PoiResultCIExyuvData>(points.Count);
        for (int index = 0; index < points.Count; index++)
        {
            var point = points[index] as JObject;
            string name = CanonicalPoiName(point?.Value<string>("Name") ?? $"P{index + 1}") + "(Lv)";
            double? value = ReadNumber(point?["Y"]);
            rows.Add(value is double luminance
                ? ItemRow(new ObjectiveTestItem { Value = luminance }, screen, name, "cd/m^2", 1)
                : InvalidRow(screen, name, "cd/m^2"));
            if (value.HasValue && point?["Point"] is JObject position
                && ReadNumber(position["PixelX"] ?? position["PixX"]) is double x
                && ReadNumber(position["PixelY"] ?? position["PixY"]) is double y)
            {
                measurements.Add(new() { Y = value.Value, Point = new() { PixelX = x, PixelY = y } });
            }
        }

        ObjectiveTestItem? Read(string name) => result[name]?.ToObject<ObjectiveTestItem>();
        ObjectiveTestItem? white = Read("AverageWhiteLuminance") ?? Read("AverageWhiteLunimance");
        ObjectiveTestItem? black = Read("AverageBlackLuminance") ?? Read("AverageBlackLunimance");
        if ((white == null || black == null) && measurements.Count == points.Count
            && ReadChessboardAverages(measurements, config) is { } averages)
        {
            white ??= new() { Value = averages.White };
            black ??= new() { Value = averages.Black };
        }
        const string whiteName = "Average_White_Lunimance", blackName = "Average_Black_Lunimance";
        rows.Add(white == null ? InvalidRow(screen, whiteName, "cd/m^2") : ItemRow(white, screen, whiteName, "cd/m^2", 1));
        rows.Add(black == null ? InvalidRow(screen, blackName, "cd/m^2") : ItemRow(black, screen, blackName, "cd/m^2", 1));
        rows.Add(ItemRow(Read("ChessboardContrast"), screen, "Contrast_radio", "", 1));
    }

    private static (double White, double Black)? ReadChessboardAverages(List<PoiResultCIExyuvData> measurements, JObject config)
    {
        try
        {
            ChessboardProcessConfig grid = config.ToObject<ChessboardProcessConfig>() ?? new();
            return ChessboardContrastCalculator.MeasureAverages(measurements, grid.RowCount, grid.ColumnCount, grid.FirstPointColor);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double? ReadNumber(JToken? token) =>
        token is JValue value && double.TryParse(Convert.ToString(value.Value, CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : null;

    private static void CollectFov(object? fov, object? fallback, string screen, List<ObjectiveTestCsvRow> rows)
    {
        foreach (var (property, name, unit) in SzCsvSchema.WhiteFov)
        {
            ObjectiveTestItem? angle = FovBatchResults.KeepMeasuredAngle(ReadItem(fov, property))
                ?? FovBatchResults.KeepMeasuredAngle(ReadItem(fallback, property));
            if (angle != null)
                rows.Add(ItemRow(angle, screen.Trim(), name, unit, 1));
        }
    }

    private static void CollectWhite(object source, UniformityDisplayFormat luminanceUniformityFormat, List<ObjectiveTestCsvRow> rows)
    {
        PoixyuvData[] points = (source.GetType().GetProperty("PoixyuvDatas")?.GetValue(source) as IEnumerable<PoixyuvData>)?.ToArray() ?? [];
        PoixyuvData?[] reportPoints = SelectWhiteReportPoints(points);
        foreach (var field in SzCsvSchema.White)
        {
            string name = field.Name;
            string unit = field.Unit;
            ReadOnlySpan<char> pointField = field.PropertyName.AsSpan();
            if (pointField is ['P', >= '1' and <= '9', _, _]
                && pointField[2..] is "Lv" or "Cx" or "Cy" or "Cu" or "Cv")
            {
                PoixyuvData? point = reportPoints[pointField[1] - '1'];
                double? value = point == null ? null : pointField[2..] switch
                {
                    "Lv" => point.Y, "Cx" => point.x, "Cy" => point.y, "Cu" => point.u, "Cv" => point.v, _ => null
                };
                rows.Add(!value.HasValue ? DefaultRow("W255", name, unit)
                    : double.IsFinite(value.Value)
                        ? new("W255", name, Number(value.Value), Number(value.Value), unit, "0", "0", "pass")
                        : InvalidRow("W255", name, unit));
                continue;
            }

            string property = field.PropertyName switch
            {
                "CenterLunimance" when source.GetType().GetProperty("CenterLuminance") != null => "CenterLuminance",
                "Center_Correlated_Color_Temperature" => "CenterCorrelatedColorTemperature",
                _ => field.PropertyName
            };
            ObjectiveTestItem? item = ReadItem(source, property);
            if (property == "AverageLuminance" && item == null && points.Length > 0)
                item = new ObjectiveTestItem { Value = points.Average(point => point.Y) };
            if (item == null && property is nameof(W255TestResult.MaximumLuminance) or nameof(W255TestResult.MinimumLuminance))
                continue;
            double factor = field.PropertyName == "LuminanceUniformity" && luminanceUniformityFormat != UniformityDisplayFormat.Decimal ? 100 : 1;
            rows.Add(ItemRow(item, "W255", name, unit, factor));
        }
    }

    private static PoixyuvData?[] SelectWhiteReportPoints(PoixyuvData[] points)
    {
        var matches = new PoixyuvData?[WhiteReportPointCount];
        Span<bool> exactMatches = stackalloc bool[WhiteReportPointCount];
        exactMatches.Clear();
        int remainingExactMatches = WhiteReportPointCount;
        foreach (PoixyuvData point in points)
        {
            ReadOnlySpan<char> original = point.Name.AsSpan();
            ReadOnlySpan<char> name = original.Trim();
            int index = name switch
            {
                ['P' or 'p', >= '1' and <= '9'] => name[1] - '1',
                ['P' or 'p', '_', >= '1' and <= '9'] => name[2] - '1',
                _ => -1,
            };
            if (index < 0 || exactMatches[index])
                continue;

            // The first exact Pn takes priority over the first trimmed, case-insensitive alias.
            if (original is ['P', >= '1' and <= '9'])
            {
                matches[index] = point;
                exactMatches[index] = true;
                if (--remainingExactMatches == 0)
                    break;
            }
            else
            {
                matches[index] ??= point;
            }
        }
        return matches;
    }

    private static void AddObject(object? source, string screen, List<ObjectiveTestCsvRow> rows, LuxMtfCsvSnapshot? mtfSnapshot)
    {
        if (source == null) return;
        if (source is MTFHV058TestResult or MTFHV048TestResult)
        {
            foreach (var (field, item) in LuxMtfCsvProjection.Project(source, mtfSnapshot))
                rows.Add(ItemRow(item, screen, field.CurrentName,
                    field.CurrentUnit, 1));
            return;
        }
        if (source is OpticCenterTestResult center)
        {
            rows.Add(ItemRow(center.OptCenterXTilt, screen, "Tilt_x", "degree", 1));
            rows.Add(ItemRow(center.OptCenterYTilt, screen, "Tilt_y", "degree", 1));
            rows.Add(ItemRow(center.OptCenterRotation, screen, "Rotation", "degree", 1));
            if (center.OptCenterX != null) rows.Add(ItemRow(center.OptCenterX, screen, nameof(center.OptCenterX), "px", 1));
            if (center.OptCenterY != null) rows.Add(ItemRow(center.OptCenterY, screen, nameof(center.OptCenterY), "px", 1));
            return;
        }

        foreach (ObjectiveTestCsvRow row in ObjectiveTestCsvRowCollector.FromObject(source, screen))
        {
            string name = row.TestItem.Trim() switch
            {
                "Center_Lunimance" or "CenterLuminance" or "CenterLunimance" => "Center_Luminance",
                SzCsvSchema.CenterU + "'" => SzCsvSchema.CenterU,
                SzCsvSchema.CenterV + "'" => SzCsvSchema.CenterV,
                "Color_Center_RMS_To_D65(Δu'v')" => "Color_Center_RMS_To_D65(DeltaUV)",
                var point when point.EndsWith("(u')", StringComparison.Ordinal) => point[..^4] + "(u)",
                var point when point.EndsWith("(v')", StringComparison.Ordinal) => point[..^4] + "(v)",
                "Conlor_Uniformity(Δu'v'max)" or "ColorUniformity" => "Color_Uniformity(uv_max)",
                "Luminance_Uniformity(min/max*100%)" or "LuminanceUniformity" => "Luminance_Uniformity(min_max_100)",
                "HorizontalTVDistortion" => "SMIA_TV_Distortion_Horizontal",
                "VerticalTVDistortion" => "SMIA_TV_Distortion_Vertical",
                "ChessboardContrast" => "Contrast_radio",
                _ => row.TestItem
            };
            double factor = name == "Luminance_Uniformity(min_max_100)" ? 100 : 1;
            string lower = Scale(row.LowerLimit, factor);
            string upper = Scale(row.UpperLimit, factor);
            string status = row.TestResult;
            if (string.IsNullOrWhiteSpace(status) || status.Equals("None", StringComparison.OrdinalIgnoreCase))
            {
                lower = string.IsNullOrWhiteSpace(lower) ? "0" : lower;
                upper = string.IsNullOrWhiteSpace(upper) ? "0" : upper;
                status = double.TryParse(Scale(row.TestValue, factor), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    && double.IsFinite(value)
                    && new ObjectiveTestItem { Value = value, LowLimit = double.Parse(lower, CultureInfo.InvariantCulture), UpLimit = double.Parse(upper, CultureInfo.InvariantCulture) }.TestResult
                    ? "pass" : "fail";
            }
            rows.Add(row with
            {
                TestItem = name,
                TestValue = Scale(row.TestValue, factor),
                MetricValue = Scale(row.TestValue, factor),
                Unit = row.Unit == "°" ? "degree"
                    : row.Unit.Equals("None", StringComparison.OrdinalIgnoreCase) ? string.Empty : row.Unit,
                LowerLimit = lower,
                UpperLimit = upper,
                TestResult = status
            });
        }
    }

    private static string CanonicalPoiName(string? name)
    {
        Match match = Regex.Match(name?.Trim() ?? string.Empty, "^P_?([1-9][0-9]*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? "P" + match.Groups[1].Value : name ?? string.Empty;
    }

    private static string MapScreen(string key) => key.Trim() switch
    {
        "VRMTFH" or "VRMTFV" => "MTF", _ => key
    };

    private static ObjectiveTestItem? ReadItem(object? source, string property) =>
        source?.GetType().GetProperty(property)?.GetValue(source) as ObjectiveTestItem;

    private static ObjectiveTestCsvRow ItemRow(ObjectiveTestItem? item, string screen, string name, string unit, double factor)
    {
        if (item == null)
            return DefaultRow(screen, name, unit);
        if (!double.IsFinite(item.Value * factor) || !double.IsFinite(item.LowLimit * factor) || !double.IsFinite(item.UpLimit * factor))
            return InvalidRow(screen, name, unit);
        return new(screen, name, Number(item.Value * factor), Number(item.Value * factor), unit,
            Number(item.LowLimit * factor), Number(item.UpLimit * factor), item.TestResult ? "pass" : "fail");
    }

    // Missing fixed SZ fields use zero for the value and both limits.
    private static ObjectiveTestCsvRow DefaultRow(string screen, string name, string unit) =>
        new(screen, name, "0", "0", unit, "0", "0", "pass");

    private static ObjectiveTestCsvRow InvalidRow(string screen, string name, string unit) =>
        new(screen, name, "", "", unit, "0", "0", "fail");

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Scale(string value, double factor) => factor == 1 ? value
        : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? Number(number * factor) : value;
}
