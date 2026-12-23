using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Process.MTF.MTF048;
using ProjectARVRPro.Process.OpticCenter;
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

    internal static void ExportHistoryCsv(IEnumerable<ProjectARVRReuslt> results, ObjectiveTestResult? summary, string filePath)
    {
        IReadOnlyList<ObjectiveTestCsvRow> rows = new FlowCsvReader().CollectRows(results, out bool hasUnreplayedSteps);
        if (rows.Count == 0 && summary == null)
            throw new InvalidOperationException(DisplayText.Get("没有可导出的单流程结果或聚合结果。"));

        if (summary != null && (rows.Count == 0 || hasUnreplayedSteps))
        {
            var replayedKeys = rows.Select(row => row.MetricKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rows = rows.Concat(ObjectiveTestResultCsvExporter.CollectRows(summary, useUniformityDisplayUnits: true)
                .Where(row => !replayedKeys.Contains(row.MetricKey))).ToArray();
        }

        if (summary?.DynamicRgbCrossResults is { Count: > 0 } rgbCross)
        {
            var existingKeys = rows.Select(row => row.MetricKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missingRgbRows = rgbCross.Where(entry => entry.Value != null)
                .SelectMany(entry => RgbCrossProcess.CollectCsvRows(entry.Value, entry.Key))
                .Where(row => existingKeys.Add(row.MetricKey));
            rows = rows.Concat(missingRgbRows).ToArray();
        }

        ExportRows(rows, filePath);
    }

    public static void ExportRows(IEnumerable<ObjectiveTestCsvRow> rows, string filePath)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        AtomicResultFile.Write(filePath, stagingPath => WriteRows(rows, stagingPath));
    }

    internal static void WriteRows(IEnumerable<ObjectiveTestCsvRow> rows, string filePath) =>
        File.WriteAllLines(filePath, new[] { Header }.Concat(rows.Select(row => row.ToCsvLine())));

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
            CollectRows(results, out _);

        internal IReadOnlyList<ObjectiveTestCsvRow> CollectRows(IEnumerable<ProjectARVRReuslt> results, out bool hasUnreplayedSteps)
        {
            hasUnreplayedSteps = false;
            var rows = new List<ObjectiveTestCsvRow>();
            foreach (var (stepRows, _) in ReadStepRows(results))
            {
                hasUnreplayedSteps |= stepRows.Count == 0;
                rows.AddRange(stepRows);
            }
            return rows;
        }

        private IEnumerable<(IReadOnlyList<ObjectiveTestCsvRow> Rows, bool CanReplaceMetrics)> ReadStepRows(IEnumerable<ProjectARVRReuslt> results)
        {
            ArgumentNullException.ThrowIfNull(results);

            IEnumerable<IProcess> processTemplates = templates ?? (IEnumerable<IProcess>)ProcessManager.GetInstance().Processes;
            var ordered = results.OrderBy(item => item.Id).ToArray();
            Dictionary<string, ProjectARVRReuslt>? lastStripeSteps = null;
            foreach (ProjectARVRReuslt result in ordered)
            {
                // Exact replay requires the process and config snapshots captured with the row.
                // Older rows fall back to the aggregate ObjectiveTestResult exporter at the caller.
                if ((result.CsvJsonReader == null && string.IsNullOrWhiteSpace(result.ViewResultJson)) ||
                    string.IsNullOrWhiteSpace(result.ProcessTypeFullName) ||
                    string.IsNullOrWhiteSpace(result.ProcessConfigJson))
                {
                    yield return ([], false);
                    continue;
                }

                IProcess? process = ResultProcessResolver.ResolveSavedForCsv(result, processTemplates, snapshots);
                if (process is RingGhostProcess ghost && result.ProcessTypeFullName == typeof(RingGhostProcess).FullName)
                    yield return ghost.ReadCsvSnapshot(result);
                else if (process is DragGhostProcess dragGhost && result.ProcessTypeFullName == typeof(DragGhostProcess).FullName)
                    yield return dragGhost.ReadCsvSnapshot(result);
                else if (process is MTF048Process)
                {
                    // A retry, a failed step or a second output key can invalidate an earlier pair.
                    lastStripeSteps ??= ordered.Where(r => r.ProcessTypeFullName == typeof(MTFH048Process).FullName ||
                            r.ProcessTypeFullName == typeof(MTFV048Process).FullName)
                        .GroupBy(r => r.ObjectiveSessionKey ?? string.Empty)
                        .ToDictionary(group => group.Key, group => group.Last());
                    var last = lastStripeSteps.GetValueOrDefault(result.ObjectiveSessionKey ?? string.Empty);
                    yield return (MTF048Process.GetObjectiveCsvRows(result, ReferenceEquals(last, result)), true);
                }
                else if (process != null)
                    yield return (process.GetObjectiveCsvRows(result), false);
                else
                    yield return ([], false);
            }
        }

        internal IReadOnlyList<ObjectiveTestResultMetric> CollectMetrics(IEnumerable<ProjectARVRReuslt> results, out bool hasUnreplayedSteps) =>
            CollectMetricRows(results, out hasUnreplayedSteps).Select(row => new ObjectiveTestResultMetric(row.MetricKey, row.MetricHeader, row.MetricValue)).ToArray();

        private List<ObjectiveTestCsvRow> CollectMetricRows(IEnumerable<ProjectARVRReuslt> results, out bool hasUnreplayedSteps)
        {
            hasUnreplayedSteps = false;
            var rows = new List<ObjectiveTestCsvRow>();
            var slots = new Dictionary<string, (int Index, int ReplaceableStep)>(StringComparer.OrdinalIgnoreCase);
            int step = 0;
            foreach (var (stepRows, canReplace) in ReadStepRows(results))
            {
                step++;
                hasUnreplayedSteps |= stepRows.Count == 0;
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

        internal void CollectMetricValues(IEnumerable<ProjectARVRReuslt> results, Dictionary<string, string> values, out bool hasUnreplayedSteps)
        {
            foreach (ObjectiveTestCsvRow row in CollectMetricRows(results, out hasUnreplayedSteps))
                values.TryAdd(row.MetricKey, row.MetricValue);
        }
    }
}
