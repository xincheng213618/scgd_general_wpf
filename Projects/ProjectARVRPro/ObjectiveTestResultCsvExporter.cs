#pragma warning disable CS0168
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.OpticCenter;
using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace ProjectARVRPro
{
    public static class ObjectiveTestResultCsvExporter
    {
        private static void CollectRows(object obj, string testScreenName, List<string> rows, bool useUniformityDisplayUnits)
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
                        rows.Add(FormatCsvRow(testScreenName, property.Name, testItem, scale));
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
        private static void CollectRowsFromList(IList list, string baseTestScreenName, List<string> rows, bool useUniformityDisplayUnits)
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

        private static void CollectRowsFromKeyedResults<T>(IReadOnlyDictionary<string, T>? results, List<string> rows, bool useUniformityDisplayUnits)
        {
            if (results == null)
                return;

            foreach (KeyValuePair<string, T> item in results)
            {
                if (item.Value is not null)
                    CollectRows(item.Value, item.Key, rows, useUniformityDisplayUnits);
            }
        }


        private static string FormatCsvRow(string testScreenName, string propertyName, ObjectiveTestItem testItem, double scale = 1)
        {
            string testResult = testItem.TestResult ? "pass" : "fail";
            string testItemName = string.IsNullOrWhiteSpace(testItem.Name) ? propertyName : testItem.Name;
            return ObjectiveTestCsvRow.FormatCsvLine(testScreenName, testItemName, FormatNumber(testItem.Value * scale), testItem.Unit,
                FormatNumber(testItem.LowLimit * scale), FormatNumber(testItem.UpLimit * scale), testResult);
        }

        private static void AddPoiRows(string screen, PoixyuvData point, List<string> rows)
        {
            rows.Add(ObjectiveTestCsvRow.FormatCsvLine(screen, $"{point.Name}(Lv)", FormatNumber(point.Y), "cd/m2", "0", "0", "None"));
            rows.Add(ObjectiveTestCsvRow.FormatCsvLine(screen, $"{point.Name}(Cx)", FormatNumber(point.x), "None", "0", "0", "None"));
            rows.Add(ObjectiveTestCsvRow.FormatCsvLine(screen, $"{point.Name}(Cy)", FormatNumber(point.y), "None", "0", "0", "None"));
            rows.Add(ObjectiveTestCsvRow.FormatCsvLine(screen, $"{point.Name}(u')", FormatNumber(point.u), "None", "0", "0", "None"));
            rows.Add(ObjectiveTestCsvRow.FormatCsvLine(screen, $"{point.Name}(v')", FormatNumber(point.v), "None", "0", "0", "None"));
        }

        private static string FormatNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        public static void ExportToCsv(ObjectiveTestResult results, string filePath) =>
            AtomicResultFile.Write(filePath, stagingPath => WriteCsv(results, stagingPath, useUniformityDisplayUnits: true));

        // The built-in LUX C_ writer uses the historic numeric scale.
        internal static void WriteCsv(ObjectiveTestResult results, string filePath, bool useUniformityDisplayUnits = false)
        {
            var rows = new List<string> { ProjectARVRResultCsvExporter.Header };
            foreach (var prop in results.GetType().GetProperties())
            {
                // Skip dynamic dictionaries - handled separately below
                if (prop.Name == nameof(ObjectiveTestResult.DynamicTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DemuraTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DynamicPoixyuvDatas) ||
                    prop.Name == nameof(ObjectiveTestResult.DynamicScreenDefectResults) ||
                    prop.Name == nameof(ObjectiveTestResult.DynamicMTFHV058TestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.MTFH07TestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.MTFV07TestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.LuminanceChromaticityTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.LuminanceChromaticityYWTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.FieldOfViewTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.RingGhostTestResults) ||
                    prop.Name == nameof(ObjectiveTestResult.ChessboardTestResults))
                    continue;

                if (prop.Name == nameof(ObjectiveTestResult.W255TestResult) &&
                    KeyedTestResultDictionary.TryGetValue(results.LuminanceChromaticityTestResults, "White", out _))
                    continue;

                if (prop.Name == nameof(ObjectiveTestResult.W51TestResult) &&
                    KeyedTestResultDictionary.TryGetValue(results.FieldOfViewTestResults, "White", out _))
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
                            rows.Add(FormatCsvRow(testScreenName, testItem.Name, testItem));
                        }
                    }
                }
            }

            CollectRowsFromKeyedResults(results.DynamicMTFHV058TestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.MTFH07TestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.MTFV07TestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.LuminanceChromaticityTestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.LuminanceChromaticityYWTestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.FieldOfViewTestResults, rows, useUniformityDisplayUnits);
            CollectRowsFromKeyedResults(results.RingGhostTestResults, rows, useUniformityDisplayUnits);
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

            File.WriteAllLines(filePath, rows);
        }
    }


}
