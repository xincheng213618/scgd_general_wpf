#pragma warning disable CS0168
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.OpticCenter;
using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;

namespace ProjectARVRPro
{
    public static class ObjectiveTestResultCsvExporter
    {
        private static void CollectRows(object obj, string testScreenName, List<ObjectiveTestCsvRow> rows, bool useUniformityDisplayUnits)
        {
            PropertyInfo[] properties = obj.GetType().GetProperties();
            bool hasMultiplePoiCollections = properties.Count(property => property.PropertyType == typeof(List<PoixyuvData>)) > 1;
            foreach (var property in properties)
            {
                if (property.PropertyType == typeof(ObjectiveTestItem))
                {
                    var testItem = (ObjectiveTestItem)property.GetValue(obj);
                    if (testItem != null)
                    {
                        double scale = useUniformityDisplayUnits ? ObjectiveTestCsvRowCollector.GetUniformityCsvScale(property, testItem) : 1;
                        rows.Add(CreateCsvRow(testScreenName, property.Name, testItem, scale));
                    }
                }
                else if (property.PropertyType == typeof(List<PoixyuvData>))
                {
                    try
                    {
                        var list = (List<PoixyuvData>)property.GetValue(obj);
                        if (list != null)
                        {
                            string poiTestScreenName = hasMultiplePoiCollections
                                ? $"{testScreenName}_{GetPoiGroupName(property.Name)}"
                                : testScreenName;
                            foreach (var item in list)
                                AddPoiRows(poiTestScreenName, item, rows);
                        }
                    }
                    catch (Exception ex)
                    {
                    }
                }
                else if (!property.PropertyType.IsValueType && property.PropertyType != typeof(string))
                {
                    try
                    {                    // Recursively process child objects
                        var childObj = property.GetValue(obj);
                        if (childObj != null)
                        {
                            CollectRows(childObj, testScreenName, rows, useUniformityDisplayUnits);
                        }

                    }
                    catch (Exception ex)
                    {

                    }
                }

            }
        }

        private static string GetPoiGroupName(string propertyName)
        {
            const string prefix = "PoixyuvDatas";
            return propertyName.StartsWith(prefix, StringComparison.Ordinal)
                ? propertyName[prefix.Length..]
                : propertyName;
        }
        /// <summary>
        /// 处理集合类型，为每个元素添加序号后缀
        /// </summary>
        private static void CollectRowsFromList(IList list, string baseTestScreenName, List<ObjectiveTestCsvRow> rows, bool useUniformityDisplayUnits)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                if (item != null)
                {
                    // 生成带序号的名称，如 MTF1, MTF2, MTF3... 
                    string indexedName = $"{baseTestScreenName}{i + 1}";
                    CollectRows(item, indexedName, rows, useUniformityDisplayUnits);
                }
            }
        }

        private static void CollectRowsFromKeyedResults<T>(IReadOnlyDictionary<string, T>? results, List<ObjectiveTestCsvRow> rows, bool useUniformityDisplayUnits)
        {
            if (results == null)
                return;

            foreach (KeyValuePair<string, T> item in results)
            {
                if (item.Value is not null)
                    CollectRows(item.Value, item.Key, rows, useUniformityDisplayUnits);
            }
        }


        private static ObjectiveTestCsvRow CreateCsvRow(string testScreenName, string propertyName, ObjectiveTestItem testItem, double scale = 1)
        {
            string testResult = testItem.TestResult ? "pass" : "fail";
            string testItemName = string.IsNullOrWhiteSpace(testItem.Name) ? propertyName : testItem.Name;
            if (testItem.MeasurementUnavailable) return ObjectiveTestCsvRow.Unavailable(testScreenName, testItemName, testItem, scale);
            return new ObjectiveTestCsvRow(testScreenName, testItemName, FormatNumber(testItem.Value * scale),
                string.IsNullOrWhiteSpace(testItem.TestValue) ? FormatNumber(testItem.Value) : testItem.TestValue,
                testItem.Unit ?? string.Empty, FormatNumber(testItem.LowLimit * scale), FormatNumber(testItem.UpLimit * scale), testResult);
        }

        private static void AddPoiRows(string screen, PoixyuvData point, List<ObjectiveTestCsvRow> rows)
        {
            rows.Add(CreatePoiRow(screen, $"{point.Name}(Lv)", point.Y, "cd/m2"));
            rows.Add(CreatePoiRow(screen, $"{point.Name}(Cx)", point.x, "None"));
            rows.Add(CreatePoiRow(screen, $"{point.Name}(Cy)", point.y, "None"));
            rows.Add(CreatePoiRow(screen, $"{point.Name}(u')", point.u, "None"));
            rows.Add(CreatePoiRow(screen, $"{point.Name}(v')", point.v, "None"));
        }

        private static ObjectiveTestCsvRow CreatePoiRow(string screen, string item, double value, string unit)
        {
            string formattedValue = FormatNumber(value);
            return new ObjectiveTestCsvRow(screen, item, formattedValue, formattedValue, unit, "0", "0", "None");
        }

        private static string FormatNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        // The built-in LUX C_ writer uses the historic numeric scale.
        internal static void WriteCsv(ObjectiveTestResult results, string filePath, bool useUniformityDisplayUnits = false)
            => ProjectARVRResultCsvExporter.WriteRows(CollectRows(results, useUniformityDisplayUnits), filePath);

        internal static IReadOnlyList<ObjectiveTestCsvRow> CollectRows(ObjectiveTestResult results, bool useUniformityDisplayUnits)
        {
            var rows = new List<ObjectiveTestCsvRow>();
            foreach (var prop in results.GetType().GetProperties())
            {
                // Skip dynamic dictionaries - handled separately below
                if (prop.Name == nameof(ObjectiveTestResult.OpticalCalibration) ||
                    prop.Name == nameof(ObjectiveTestResult.Mtf048) ||
                    prop.Name == nameof(ObjectiveTestResult.DynamicTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DemuraTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DynamicPoixyuvDatas) ||
                    prop.Name == nameof(ObjectiveTestResult.DynamicScreenDefectResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DynamicRgbCrossResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DynamicMTFHV058TestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.MTFHV0478_5TestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.CustomMTFTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.MTFH07TestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.MTFV07TestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.LuminanceChromaticityTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.LuminanceChromaticityYWTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.FieldOfViewTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.BlackTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DistortionTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.OpticCenterTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.RingGhostTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.LineGhostTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.TrailingWidthTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.StrayLightTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DragGhostTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.ChessboardTestResults))
                    continue;

                if (prop.Name == nameof(ObjectiveTestResult.W255TestResult) &&
                    KeyedTestResultDictionary.TryGetValue(results.LuminanceChromaticityTestResults, "White", out _))
                    continue;

                if (prop.Name == nameof(ObjectiveTestResult.W51TestResult) &&
                    FieldOfViewCompatibility.FindKeyedWhite(results) != null)
                    continue;

                if (prop.Name == nameof(ObjectiveTestResult.BlackTestResult) &&
                    KeyedTestResultDictionary.HasValue(results.BlackTestResults, BlackProcessConfig.DefaultKey))
                    continue;

                if (prop.Name == nameof(ObjectiveTestResult.ChessboardTestResult) &&
                    KeyedTestResultDictionary.TryGetValue(results.ChessboardTestResults, "Chessboard", out _))
                    continue;

                if (!prop.PropertyType.IsValueType && prop.PropertyType != typeof(string))
                {

                    var displayNameAttr = prop.GetCustomAttribute<DisplayNameAttribute>();
                    var raw = displayNameAttr?.DisplayName ?? prop.Name;

                    // Recursively process child objects
                    var childObj = prop.GetValue(results);
                    if (childObj != null)
                    {
                        if (childObj is OpticCenterTestResult center)
                            raw = center.GetOutputKey();

                        // 检查是否为泛型集合类型 (如 List<T>)
                        if (childObj is IList list && prop.PropertyType.IsGenericType)
                        {
                            CollectRowsFromList(list, raw, rows, useUniformityDisplayUnits);
                        }
                        else
                        {
                            // 非集合类型，保持原有逻辑
                            CollectRows(childObj, raw, rows, useUniformityDisplayUnits);
                        }
                    }
                }
            }

            // Export dynamic test results from dictionary
            if (results.DynamicTestResults != null)
            {
                foreach (var kvp in results.DynamicTestResults)
                {
                    string testScreenName = kvp.Key;
                    foreach (var testItem in kvp.Value)
                    {
                        if (testItem != null)
                        {
                            rows.Add(CreateCsvRow(testScreenName, testItem.Name, testItem, testItem.DisplayAsPercentage ? 100 : 1));
                        }
                    }
                }
            }

            if (results.Mtf048 != null) rows.AddRange(results.Mtf048.GetRows());
            CollectRowsFromKeyedResults(results.DynamicMTFHV058TestResults, rows, useUniformityDisplayUnits);
            if (results.MTFHV0478_5TestResults != null)
                foreach (var (screen, mtf) in results.MTFHV0478_5TestResults)
                    rows.AddRange(ObjectiveTestCsvRowCollector.FromObject(mtf, screen));
            AddCustomMtfRows(results, rows);
            CollectRowsFromKeyedResults(results.MTFH07TestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.MTFV07TestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.LuminanceChromaticityTestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.LuminanceChromaticityYWTestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.FieldOfViewTestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.BlackTestResults, rows, useUniformityDisplayUnits);
            foreach (var (key, source) in ObjectiveTestCsvRowCollector.EnumerateScreens(results, results.DistortionTestResults))
                rows.AddRange(ObjectiveTestCsvRowCollector.FromObject(source, key, useUniformityDisplayUnits));
            foreach (var (key, source) in ObjectiveTestCsvRowCollector.EnumerateScreens(results, results.OpticCenterTestResults))
                rows.AddRange(ObjectiveTestCsvRowCollector.FromObject(source, key, useUniformityDisplayUnits));
            CollectRowsFromKeyedResults(results.RingGhostTestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.LineGhostTestResults, rows, useUniformityDisplayUnits);
            if (results.TrailingWidthTestResults != null)
                foreach (var (screen, result) in results.TrailingWidthTestResults)
                    rows.AddRange(ObjectiveTestCsvRowCollector.FromObject(result, screen));
            if (results.StrayLightTestResults != null)
            {
                foreach (var (screen, item) in results.StrayLightTestResults)
                    if (item != null)
                        rows.Add(CreateCsvRow(screen, StrayLightProcess.MetricName, item));
            }
            CollectRowsFromKeyedResults(results.DragGhostTestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.ChessboardTestResults, rows, useUniformityDisplayUnits);

            if (results.DynamicPoixyuvDatas != null)
            {
                foreach (var kvp in results.DynamicPoixyuvDatas)
                {
                    string testScreenName = kvp.Key;
                    foreach (var item in kvp.Value)
                        AddPoiRows(testScreenName, item, rows);
                }
            }

            return rows;
        }

        internal static void AddCustomMtfRows(ObjectiveTestResult result, List<ObjectiveTestCsvRow> rows)
        {
            if (result.CustomMTFTestResults == null) return;
            foreach (var (screen, items) in result.CustomMTFTestResults)
            {
                if (items == null) continue;
                foreach (var (name, item) in items)
                    if (item != null)
                        rows.Add(CreateCsvRow(screen, name, item, item.DisplayAsPercentage ? 100 : 1));
            }
        }
    }


}
