using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Ghost;
using System.IO;

namespace ProjectARVRPro;

public static class ProjectARVRResultCsvExporter
{
    public const string Header = "Test_Screen,Test_item,Test_Value,unit,lower_limit,upper_limit,Test_Result";

    internal static string BuildFileName(string? serialNumber, DateTime timestamp) =>
        ColorVision.Common.Utilities.Tool.SanitizeFileName($"TestResults_{serialNumber}_{timestamp:yyyyMMdd_HHmmss}_.csv");

    public static IReadOnlyList<ObjectiveTestCsvRow> CollectRows(IEnumerable<ProjectARVRReuslt> results)
        => new FlowCsvReader().CollectRows(results);

    public static void ExportToCsv(IEnumerable<ProjectARVRReuslt> results, string filePath)
    {
        ExportRows(CollectRows(results), filePath);
    }

    public static void ExportRows(IEnumerable<ObjectiveTestCsvRow> rows, string filePath)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        AtomicResultFile.Write(filePath, stagingPath =>
            File.WriteAllLines(stagingPath, new[] { Header }.Concat(rows.Select(row => row.ToCsvLine()))));
    }

    public static IReadOnlyList<ObjectiveTestResultMetric> CollectMetrics(IEnumerable<ProjectARVRReuslt> results)
        => new FlowCsvReader().CollectMetrics(results);

    internal static FlowCsvReader? CreateReaderForTransientPayloads(IEnumerable<ProjectARVRReuslt> results)
    {
        if (JsonConvert.DefaultSettings != null)
            return null;

        // Resolve against the same templates used to check whether an extractor only borrows the result.
        IProcess[] templates = ProcessManager.GetInstance().Processes.ToArray();
        var supportedTypes = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (IProcess template in templates)
        {
            Type type = template.GetType();
            if (type.FullName is string name)
                supportedTypes.TryAdd(name, ResultProcessResolver.IsReadOnlyCsvExtractor(type));
        }

        return results.All(result => string.IsNullOrWhiteSpace(result.ProcessTypeFullName)
            || string.IsNullOrWhiteSpace(result.ProcessConfigJson) || supportedTypes.GetValueOrDefault(result.ProcessTypeFullName))
            ? new FlowCsvReader(templates) : null;
    }

    internal sealed class FlowCsvReader(IProcess[]? templates = null)
    {
        private readonly Dictionary<(string ProcessType, string? ConfigJson), IProcess> snapshots = [];

        internal IReadOnlyList<ObjectiveTestCsvRow> CollectRows(IEnumerable<ProjectARVRReuslt> results) =>
            ReadStepRows(results).SelectMany(static step => step.Rows).ToList();

        private IEnumerable<(IReadOnlyList<ObjectiveTestCsvRow> Rows, bool CanReplaceMetrics)> ReadStepRows(IEnumerable<ProjectARVRReuslt> results)
        {
            ArgumentNullException.ThrowIfNull(results);

            IEnumerable<IProcess> processTemplates = templates ?? (IEnumerable<IProcess>)ProcessManager.GetInstance().Processes;
            foreach (ProjectARVRReuslt result in results.OrderBy(item => item.Id))
            {
                // Exact replay requires the process and config snapshots captured with the row.
                // Older rows fall back to the aggregate ObjectiveTestResult exporter at the caller.
                if ((result.CsvJsonReader == null && string.IsNullOrWhiteSpace(result.ViewResultJson)) ||
                    string.IsNullOrWhiteSpace(result.ProcessTypeFullName) ||
                    string.IsNullOrWhiteSpace(result.ProcessConfigJson))
                    continue;

                IProcess? process = ResultProcessResolver.ResolveSavedForCsv(result, processTemplates, snapshots);
                if (process is RingGhostProcess ghost && result.ProcessTypeFullName == typeof(RingGhostProcess).FullName)
                    yield return ghost.ReadCsvSnapshot(result);
                else if (process != null)
                    yield return (process.GetObjectiveCsvRows(result), false);
            }
        }

        internal IReadOnlyList<ObjectiveTestResultMetric> CollectMetrics(IEnumerable<ProjectARVRReuslt> results) =>
            CollectMetricRows(results).Select(row => new ObjectiveTestResultMetric(row.MetricKey, row.MetricHeader, row.MetricValue)).ToArray();

        private List<ObjectiveTestCsvRow> CollectMetricRows(IEnumerable<ProjectARVRReuslt> results)
        {
            var rows = new List<ObjectiveTestCsvRow>();
            var slots = new Dictionary<string, (int Index, int ReplaceableStep)>(StringComparer.OrdinalIgnoreCase);
            int step = 0;
            foreach (var (stepRows, canReplace) in ReadStepRows(results))
            {
                step++;
                foreach (ObjectiveTestCsvRow row in stepRows)
                {
                    string key = row.MetricKey;
                    if (slots.TryAdd(key, (rows.Count, canReplace ? step : 0)))
                    {
                        rows.Add(row);
                    }
                    else if (canReplace)
                    {
                        var slot = slots[key];
                        if (slot.ReplaceableStep > 0 && slot.ReplaceableStep < step)
                        {
                            // Keep the original column identity and update only its value from the newer step.
                            rows[slot.Index] = rows[slot.Index] with { MetricValue = row.MetricValue };
                            slots[key] = (slot.Index, step);
                        }
                    }
                }
            }
            return rows;
        }

        internal void CollectMetricValues(IEnumerable<ProjectARVRReuslt> results, Dictionary<string, string> values)
        {
            foreach (ObjectiveTestCsvRow row in CollectMetricRows(results))
                values.TryAdd(row.MetricKey, row.MetricValue);
        }
    }
}
