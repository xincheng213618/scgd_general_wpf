using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.DemuraAOI;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.W255;
using System.Buffers;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ProjectARVRPro;

public sealed record ObjectiveTestCsvRow(
    string TestScreen,
    string TestItem,
    string TestValue,
    string MetricValue,
    string Unit,
    string LowerLimit,
    string UpperLimit,
    string TestResult)
{
    private static readonly SearchValues<char> CsvSpecialCharacters = SearchValues.Create(",\"\r\n");

    public string MetricKey => (string.IsNullOrWhiteSpace(TestScreen) ? "Result" : TestScreen.Trim()) +
        ObjectiveTestResultMetricCollector.KeySeparator + (string.IsNullOrWhiteSpace(TestItem) ? "Item" : TestItem.Trim());
    public string MetricHeader => $"{TestScreen}_{TestItem}";

    public string ToCsvLine() => FormatCsvLine(TestScreen, TestItem, TestValue, Unit, LowerLimit, UpperLimit, TestResult);

    internal static ObjectiveTestCsvRow Unavailable(string screen, string name, ObjectiveTestItem item, double scale) =>
        new(screen, name, "", "", item.Unit ?? "", (item.LowLimit * scale).ToString("R", CultureInfo.InvariantCulture),
            (item.UpLimit * scale).ToString("R", CultureInfo.InvariantCulture), "fail");

    internal static string FormatCsvLine(params string?[] fields) => string.Join(",", fields.Select(EscapeCsvField));

    internal static string EscapeCsvField(string? field)
    {
        if (field == null)
            return string.Empty;

        return field.AsSpan().IndexOfAny(CsvSpecialCharacters) < 0 ? field : $"\"{field.Replace("\"", "\"\"")}\"";
    }
}

public static class ObjectiveTestCsvRowCollector
{
    // Fixed fields and dynamic rows own the original CSV positions and customer names.
    // Keyed geometry supplies only missing measurements, including keyed-only history.
    internal static IEnumerable<(string Key, object Source)> EnumerateScreens(ObjectiveTestResult result, IDictionary? screens,
        IReadOnlySet<string>? fixedAxisScreens = null)
    {
        if (screens == null) yield break;
        foreach (DictionaryEntry entry in screens)
        {
            if (entry.Value is not { } source) continue;
            string key = entry.Key.ToString() ?? string.Empty;
            if (source is DistortionTestResult && result.DistortionTestResult != null
                && KeyedTestResultDictionary.IsKey(key, DistortionProcessConfig.DefaultKey))
                continue;
            if (source is OpticCenterTestResult && KeyedTestResultDictionary.IsKey(result.OpticCenterTestResult?.GetOutputKey(), key))
                continue;

            if (source is DistortionTestResult or OpticCenterTestResult
                && result.DynamicTestResults?.TryGetValue(key, out var published) == true && published is { Count: > 0 })
            {
                var items = source is DistortionTestResult distortion
                    ? DistortionBatchResults.GetItems(distortion)
                    : OpticCenterBatchResults.GetItems((OpticCenterTestResult)source);
                var names = published.Select(item => item?.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missing = items.ToList();
                if (missing.RemoveAll(item => names.Contains(item.Name)) > 0)
                {
                    if (missing.Count == 0) continue;
                    source = missing;
                }
            }
            // Keep custom screens in their original optical, image, then pixel coordinate order.
            if (source is OpticCenterTestResult center && !KeyedTestResultDictionary.IsKey(key, OpticCenterProcessConfig.DefaultKey)
                && fixedAxisScreens?.Contains(key) != true)
                source = OpticCenterBatchResults.GetItems(center);
            yield return (key, source);
        }
    }

    public static IReadOnlyList<ObjectiveTestCsvRow> FromJson<TResult>(string? json, string testScreen)
        where TResult : class
    {
        if (string.IsNullOrWhiteSpace(testScreen))
            return Array.Empty<ObjectiveTestCsvRow>();
        return FromObject(ReadResult<TResult>(json), testScreen, useUniformityDisplayUnits: true);
    }

    internal static TResult? ReadResult<TResult>(string? json) where TResult : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonConvert.DeserializeObject<TResult>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<ObjectiveTestCsvRow> FromReader<TResult>(TextReader text, string testScreen)
        where TResult : class => FromObject(ReadResult<TResult>(text), testScreen, useUniformityDisplayUnits: true);

    internal static TResult? ReadResult<TResult>(TextReader text) where TResult : class
    {
        if (JsonConvert.DefaultSettings != null)
            return ReadResult<TResult>(text.ReadToEnd());

        using var json = new JsonTextReader(text) { CloseInput = false };
        var serializer = JsonSerializer.Create();
        serializer.CheckAdditionalContent = true;
        TResult? result;
        try
        {
            result = serializer.Deserialize<TResult>(json);
        }
        catch (JsonException)
        {
            result = null;
        }

        // A JSON error or early parser exit must still surface corruption in the compressed tail.
        Span<char> buffer = stackalloc char[1024];
        while (text.Read(buffer) > 0) { }
        return result;
    }

    internal static IReadOnlyList<ObjectiveTestCsvRow> FromObject(object? result, string testScreen, bool useUniformityDisplayUnits = false)
    {
        if (result == null || string.IsNullOrWhiteSpace(testScreen))
            return Array.Empty<ObjectiveTestCsvRow>();

        var rows = new List<ObjectiveTestCsvRow>();
        Collect(result, testScreen.Trim(), rows, useUniformityDisplayUnits);
        return rows;
    }

    private static void Collect(object source, string testScreen, ICollection<ObjectiveTestCsvRow> rows, bool useUniformityDisplayUnits)
    {
        if (source is IEnumerable<ObjectiveTestItem> rootItems)
        {
            foreach (ObjectiveTestItem? item in rootItems)
            {
                if (item != null)
                    rows.Add(CreateItemRow(testScreen, item.Name, item));
            }
            return;
        }

        if (source is IEnumerable<PoixyuvData> rootPois)
        {
            foreach (PoixyuvData? poi in rootPois)
            {
                if (poi != null)
                    AddPoiRows(testScreen, poi, rows);
            }
            return;
        }

        // Dynamic processes persist the exact objective output in Items. Prefer it over
        // walking compatibility/detail properties so the same metric is not exported twice.
        PropertyInfo? itemsProperty = source.GetType().GetProperty("Items", BindingFlags.Public | BindingFlags.Instance);
        if (itemsProperty?.GetValue(source) is IEnumerable<ObjectiveTestItem> directItems)
        {
            bool useDemuraUniformityDisplayUnits = useUniformityDisplayUnits && source is DemuraAoiTestResult;
            foreach (ObjectiveTestItem? item in directItems)
            {
                if (item == null)
                    continue;
                double scale = item.DisplayAsPercentage ||
                    (useDemuraUniformityDisplayUnits && item is { Name: DemuraAoiEvaluator.W255UniformityItemName, Unit: "%" }) ? 100 : 1;
                rows.Add(CreateItemRow(testScreen, item.Name, item, scale));
            }
            return;
        }

        ResultPropertySet properties = ResultPropertySet.For(source.GetType());
        foreach (PropertyInfo property in properties.OrderedProperties)
        {
            object? value;
            try
            {
                value = property.GetValue(source);
            }
            catch
            {
                continue;
            }

            if (value is ObjectiveTestItem item)
            {
                double scale = useUniformityDisplayUnits ? GetUniformityCsvScale(property, item) : 1;
                rows.Add(CreateItemRow(testScreen, property.Name, item, scale));
            }
            else if (value is IEnumerable<ObjectiveTestItem> items)
            {
                foreach (ObjectiveTestItem? collectionItem in items)
                {
                    if (collectionItem != null)
                        rows.Add(CreateItemRow(testScreen, collectionItem.Name, collectionItem));
                }
            }
            else if (value is IEnumerable<PoixyuvData> pois)
            {
                string poiTestScreen = properties.HasMultiplePoiCollections
                    ? $"{testScreen}_{GetPoiGroupName(property.Name)}"
                    : testScreen;
                foreach (PoixyuvData? poi in pois)
                {
                    if (poi != null)
                        AddPoiRows(poiTestScreen, poi, rows);
                }
            }
            else if (value != null &&
                     !property.PropertyType.IsValueType &&
                     property.PropertyType != typeof(string) &&
                     value is not IEnumerable)
            {
                Collect(value, testScreen, rows, useUniformityDisplayUnits);
            }
        }
    }

    // These fields store ratios regardless of the display unit selected for the snapshot.
    internal static double GetUniformityCsvScale(PropertyInfo property, ObjectiveTestItem item)
    {
        if (item.Unit != "%")
            return 1;

        Type? resultType = property.DeclaringType;
        if (resultType == typeof(W255TestResult) || resultType == typeof(LuminanceChromaticityTestResult))
            return property.Name is nameof(W255TestResult.LuminanceUniformity) or nameof(W255TestResult.ColorUniformity)
                or nameof(W255TestResult.WaveguideUniformity) ? 100 : 1;

        if (resultType == typeof(LuminanceChromaticityYWTestResult))
            return property.Name is nameof(LuminanceChromaticityYWTestResult.LuminanceUniformity12X7)
                or nameof(LuminanceChromaticityYWTestResult.LuminanceUniformity8X7) ? 100 : 1;

        return 1;
    }

    private static ObjectiveTestCsvRow CreateItemRow(string testScreen, string fallbackItemName, ObjectiveTestItem item, double scale = 1)
    {
        string itemName = string.IsNullOrWhiteSpace(item.Name) ? fallbackItemName : item.Name;
        if (item.MeasurementUnavailable) return ObjectiveTestCsvRow.Unavailable(testScreen, itemName, item, scale);
        string rawValue = item.Value.ToString("R", CultureInfo.InvariantCulture);
        string metricValue = string.IsNullOrWhiteSpace(item.TestValue)
            ? rawValue
            : item.TestValue;
        return new ObjectiveTestCsvRow(
            testScreen,
            itemName,
            scale == 1 ? rawValue : (item.Value * scale).ToString("R", CultureInfo.InvariantCulture),
            metricValue,
            item.Unit ?? string.Empty,
            (item.LowLimit * scale).ToString("R", CultureInfo.InvariantCulture),
            (item.UpLimit * scale).ToString("R", CultureInfo.InvariantCulture),
            item.TestResult ? "pass" : "fail");
    }

    private static void AddPoiRows(string testScreen, PoixyuvData poi, ICollection<ObjectiveTestCsvRow> rows)
    {
        string poiName = string.IsNullOrWhiteSpace(poi.Name) ? "POI" : poi.Name;
        AddPoiRow(testScreen, $"{poiName}(Lv)", poi.Y, "cd/m2", rows);
        AddPoiRow(testScreen, $"{poiName}(Cx)", poi.x, "None", rows);
        AddPoiRow(testScreen, $"{poiName}(Cy)", poi.y, "None", rows);
        AddPoiRow(testScreen, $"{poiName}(u')", poi.u, "None", rows);
        AddPoiRow(testScreen, $"{poiName}(v')", poi.v, "None", rows);
    }

    private static void AddPoiRow(string testScreen, string itemName, double value, string unit, ICollection<ObjectiveTestCsvRow> rows)
    {
        string formattedValue = value.ToString("R", CultureInfo.InvariantCulture);
        rows.Add(new ObjectiveTestCsvRow(testScreen, itemName, formattedValue, formattedValue, unit, "0", "0", "None"));
    }

    private static string GetPoiGroupName(string propertyName)
    {
        const string prefix = "PoixyuvDatas";
        return propertyName.StartsWith(prefix, StringComparison.Ordinal)
            ? propertyName[prefix.Length..]
            : propertyName;
    }
}

internal sealed class ResultPropertySet
{
    private static readonly ConditionalWeakTable<Type, ResultPropertySet> Cache = new();

    internal PropertyInfo[] OrderedProperties { get; }
    internal bool HasMultiplePoiCollections { get; }

    private ResultPropertySet(Type type)
    {
        OrderedProperties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(property => property.MetadataToken)
            .ToArray();
        HasMultiplePoiCollections = OrderedProperties.Count(property =>
            typeof(IEnumerable<PoixyuvData>).IsAssignableFrom(property.PropertyType)) > 1;
    }

    internal static ResultPropertySet For(Type type) => Cache.GetValue(type, static key => new ResultPropertySet(key));
}
