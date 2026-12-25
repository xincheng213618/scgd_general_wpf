using FlowEngineLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.MTF.MTFHV048;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.Uniformity;
using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace ProjectARVRPro.Exports.Lux;

internal static class LuxCsvProjector
{
    private const int WhiteReportPointCount = 9;

    internal static bool RequiresFlowPayload(ProjectARVRReuslt result) =>
        LuxMtfCsvProjection.IsSnapshotSource(result) || IsChessboardSnapshotSource(result);

    private static bool IsChessboardSnapshotSource(ProjectARVRReuslt result) => result.FlowStatus == FlowStatus.Completed
        && result.ProcessTypeFullName is "ProjectARVRPro.Process.Chessboard.ChessboardProcess" or "ProjectARVRPro.Process.Chessboard.ChessboardDynamicProcess";

    internal static IReadOnlyList<ObjectiveTestCsvRow> CollectRows(ObjectiveTestResult result, LuxCsvFormat format, IReadOnlyList<ProjectARVRReuslt>? flowResults = null,
        LuxMtfPointFormat mtfPointFormat = LuxMtfPointFormat.Mtf058, UniformityDisplayFormat luminanceUniformityFormat = UniformityDisplayFormat.Percentage)
    {
        ArgumentNullException.ThrowIfNull(result);
        var rows = new List<ObjectiveTestCsvRow>();
        Dictionary<string, JObject> chessboards = ReadChessboardSnapshots(flowResults);
        var mtfSnapshots = LuxMtfCsvProjection.ReadSnapshots(flowResults);
        var fixedAxisScreens = ReadFixedAxisScreens(flowResults);
        object? white = KeyedTestResultDictionary.TryGetValue(result.LuminanceChromaticityTestResults, "White", out var keyedWhite)
            ? keyedWhite : result.W255TestResult;
        object? fov = (object?)FieldOfViewCompatibility.FindKeyedWhite(result) ?? result.W51TestResult;
        if (white != null)
            CollectWhite(white, fov, format, luminanceUniformityFormat, rows);
        else if (fov != null)
            AddObject(fov, "W255", format, rows, null, mtfPointFormat);

        foreach (var chessboard in chessboards)
            CollectChessboard(chessboard.Key, chessboard.Value, rows);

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
                    if (property.Name == nameof(ObjectiveTestResult.FieldOfViewTestResults) && ReferenceEquals(source, fov))
                        continue;
                    // Snapshot keys identify the process output even when the report aliases its screen name.
                    LuxMtfCsvSnapshot? snapshot = mtfSnapshots.GetValueOrDefault((typeof(MTFHV058TestResult), key.Trim(), 0));
                    AddObject(source, MapScreen(key), format, rows, snapshot, mtfPointFormat);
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
                    AddObject(item, outputKey, format, rows, snapshot, mtfPointFormat);
                }
            }
            else
            {
                AddObject(value, value is OpticCenterTestResult center ? center.GetOutputKey() : screen, format, rows, null, mtfPointFormat);
            }
        }
        return rows;
    }

    // Only a LUX reply step uses the legacy axis labels for a custom screen.
    internal static HashSet<string> ReadFixedAxisScreens(IReadOnlyList<ProjectARVRReuslt>? results)
    {
        var screens = new HashSet<string>(StringComparer.Ordinal);
        if (results == null) return screens;
        foreach (var step in results.OrderBy(step => step.Id))
        {
            bool lux = step.ProcessTypeFullName == typeof(OpticCenterLuxProcess).FullName;
            bool combined = step.ProcessTypeFullName == typeof(FieldOfViewCrossProcess).FullName;
            if ((!lux && !combined && step.ProcessTypeFullName != typeof(OpticCenterProcess).FullName)
                || step.FlowStatus != FlowStatus.Completed || string.IsNullOrWhiteSpace(step.ProcessConfigJson))
                continue;
            try
            {
                var config = JObject.Parse(step.ProcessConfigJson);
                if (config[combined ? "CenterKey" : "Key"] is not JValue { Value: string name }) continue;
                string key = OpticCenterProcessConfig.NormalizeKey(name);
                if (lux) screens.Add(key);
                else screens.Remove(key);
            }
            catch (JsonException) { } // Unreadable metadata still leaves the measured fields available.
        }
        return screens;
    }

    private static Dictionary<string, JObject> ReadChessboardSnapshots(IReadOnlyList<ProjectARVRReuslt>? results)
    {
        var snapshots = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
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
                snapshots[key] = data;
            }
            catch (JsonException) { /* Older aggregate results remain available below. */ }
        }
        return snapshots;
    }

    private static void CollectChessboard(string key, JObject result, List<ObjectiveTestCsvRow> rows)
    {
        var points = (JArray)result["PoixyuvDatas"]!;
        string screen = key == "Chessboard" ? points.Count switch
        {
            16 => "Chessborad_4x4", 25 => "Chessborad_5x5", 35 or 36 => "Chessborad_6x6", _ => key
        } : key;
        int index = 0;
        foreach (var point in points)
        {
            index++;
            string name = CanonicalPoiName(point.Value<string>("Name") ?? $"P{index}");
            rows.Add(ItemRow(new ObjectiveTestItem { Value = point.Value<double?>("Y") ?? 0 }, screen, name + "(Lv)", "cd/m^2", 1));
        }
        ObjectiveTestItem? Read(string name) => result[name]?.ToObject<ObjectiveTestItem>();
        rows.Add(ItemRow(Read("AverageWhiteLuminance") ?? Read("AverageWhiteLunimance"), screen, "Average_White_Lunimance", "cd/m^2", 1));
        rows.Add(ItemRow(Read("AverageBlackLuminance") ?? Read("AverageBlackLunimance"), screen, "Average_Black_Lunimance", "cd/m^2", 1));
        rows.Add(ItemRow(Read("ChessboardContrast"), screen, "Contrast_radio", "", 1));
    }

    private static void CollectWhite(object source, object? fov, LuxCsvFormat format, UniformityDisplayFormat luminanceUniformityFormat, List<ObjectiveTestCsvRow> rows)
    {
        PoixyuvData[] points = (source.GetType().GetProperty("PoixyuvDatas")?.GetValue(source) as IEnumerable<PoixyuvData>)?.ToArray() ?? [];
        PoixyuvData?[] reportPoints = SelectWhiteReportPoints(points);
        foreach (LuxCsvField field in LuxCsvSchema.White)
        {
            if (format == LuxCsvFormat.Current && !field.CurrentVisible && ReadItem(fov, field.PropertyName) == null)
                continue;
            string name = format == LuxCsvFormat.Legacy ? field.LegacyName : field.CurrentName;
            string unit = format == LuxCsvFormat.Legacy ? field.LegacyUnit : field.CurrentUnit;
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
            if (field.PropertyName.EndsWith("FieldOfViewAngle", StringComparison.Ordinal))
                item = ReadItem(fov, field.PropertyName) ?? item;
            // LUX clients use the same item name for both numeric formats.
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

    private static void AddObject(object? source, string screen, LuxCsvFormat format, List<ObjectiveTestCsvRow> rows, LuxMtfCsvSnapshot? mtfSnapshot, LuxMtfPointFormat mtfPointFormat)
    {
        if (source == null) return;
        if (source is MTFHV058TestResult or MTFHV048TestResult)
        {
            foreach (var (field, item) in LuxMtfCsvProjection.Project(source, mtfSnapshot))
                rows.Add(ItemRow(item, screen, LuxCsvSchema.MtfName(field, format, mtfPointFormat),
                    format == LuxCsvFormat.Legacy ? field.LegacyUnit : field.CurrentUnit, 1));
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

    // Missing fixed fields use zero for the value and both limits.
    private static ObjectiveTestCsvRow DefaultRow(string screen, string name, string unit) =>
        new(screen, name, "0", "0", unit, "0", "0", "pass");

    private static ObjectiveTestCsvRow InvalidRow(string screen, string name, string unit) =>
        new(screen, name, "", "", unit, "0", "0", "fail");

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Scale(string value, double factor) => factor == 1 ? value
        : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? Number(number * factor) : value;
}
