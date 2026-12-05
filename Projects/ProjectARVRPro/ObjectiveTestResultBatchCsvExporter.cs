using Newtonsoft.Json;
using System.Globalization;
using System.IO;
using System.Text;

namespace ProjectARVRPro
{
    public static class ObjectiveTestResultBatchCsvExporter
    {
        private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff";
        private static readonly string[] FixedHeaders = ["SN", "开始时间", "结束时间"];

        public static void ExportToCsv(IEnumerable<ObjectiveTestResultRecord> records, string filePath)
            => ExportToCsv(records, new Dictionary<int, IReadOnlyList<ProjectARVRReuslt>>(), filePath);

        public static void ExportToCsv(
            IEnumerable<ObjectiveTestResultRecord> records,
            IReadOnlyDictionary<int, IReadOnlyList<ProjectARVRReuslt>> flowResultsByRecordId,
            string filePath)
        {
            ArgumentNullException.ThrowIfNull(records);
            ArgumentNullException.ThrowIfNull(flowResultsByRecordId);
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

            List<ObjectiveTestResultRecord> recordList = records.ToList();
            AtomicResultFile.Write(filePath, path => WriteCsv(recordList,
                index => new FlowRow(flowResultsByRecordId.GetValueOrDefault(recordList[index].Id), null, null), path));
        }

        internal readonly record struct FlowRow(
            IReadOnlyList<ProjectARVRReuslt>? Results,
            ProjectARVRResultCsvExporter.FlowCsvReader? Reader,
            ResultJsonPayloadStorage.BatchViewPayloads? Payloads);

        internal static void WriteCsv(
            IReadOnlyList<ObjectiveTestResultRecord> records,
            Func<int, FlowRow> getFlowRow,
            string filePath,
            Func<ObjectiveTestResultRecord, string?>? getFallbackSummary = null)
        {
            var fallbackReader = new ProjectARVRResultCsvExporter.FlowCsvReader();
            IReadOnlyList<ObjectiveTestResultMetric> columns = Array.Empty<ObjectiveTestResultMetric>();
            int headerSourceIndex = 0;
            for (; headerSourceIndex < records.Count; headerSourceIndex++)
            {
                columns = CollectMetrics(records[headerSourceIndex], getFlowRow(headerSourceIndex), fallbackReader, getFallbackSummary);
                if (columns.Count > 0)
                    break;
            }

            using var writer = new StreamWriter(filePath, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            writer.NewLine = "\r\n";
            WriteRow(writer, FixedHeaders.Concat(columns.Select(column => column.Header)));

            Dictionary<string, string>? values = null;
            string? emptyMetricFields = null;
            for (int index = 0; index < records.Count; index++)
            {
                ObjectiveTestResultRecord record = records[index];
                if (index > headerSourceIndex)
                {
                    values ??= new Dictionary<string, string>(columns.Count, StringComparer.OrdinalIgnoreCase);
                    values.Clear();
                    CollectMetricValues(record, getFlowRow(index), fallbackReader, getFallbackSummary, values);
                }

                writer.Write(ObjectiveTestCsvRow.EscapeCsvField(record.SN));
                writer.Write(',');
                writer.Write(record.CreateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(record.UpdateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture));

                bool useHeaderValues = index == headerSourceIndex;
                if (useHeaderValues || values is { Count: > 0 })
                {
                    foreach (ObjectiveTestResultMetric column in columns)
                    {
                        writer.Write(',');
                        string? value = useHeaderValues ? column.Value : values?.GetValueOrDefault(column.Key);
                        writer.Write(ObjectiveTestCsvRow.EscapeCsvField(value));
                    }
                }
                else
                {
                    writer.Write(emptyMetricFields ??= new string(',', columns.Count));
                }
                writer.WriteLine();
            }
        }

        private static IReadOnlyList<ObjectiveTestResultMetric> CollectMetrics(
            ObjectiveTestResultRecord record,
            FlowRow flowRow,
            ProjectARVRResultCsvExporter.FlowCsvReader fallbackReader,
            Func<ObjectiveTestResultRecord, string?>? getFallbackSummary)
        {
            IReadOnlyList<ObjectiveTestResultMetric> flowMetrics = [];
            if (flowRow.Results is { } flowResults)
            {
                try
                {
                    flowRow.Payloads?.Decode(flowResults);
                    flowMetrics = (flowRow.Reader ?? fallbackReader).CollectMetrics(flowResults, out bool hasUnreplayedSteps);
                    if (flowMetrics.Count > 0 && !hasUnreplayedSteps)
                        return flowMetrics;
                }
                finally
                {
                    flowRow.Payloads?.Release(flowResults);
                }
            }

            ObjectiveTestResult? summary = ReadSummary(record, getFallbackSummary);
            if (summary == null)
                return flowMetrics;

            // The summary is record-wide. Add only missing metric identities; a replayed blank is still authoritative.
            return flowMetrics.Concat(ObjectiveTestResultMetricCollector.Collect(summary))
                .DistinctBy(metric => metric.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static void CollectMetricValues(
            ObjectiveTestResultRecord record,
            FlowRow flowRow,
            ProjectARVRResultCsvExporter.FlowCsvReader fallbackReader,
            Func<ObjectiveTestResultRecord, string?>? getFallbackSummary,
            Dictionary<string, string> values)
        {
            if (flowRow.Results is { } flowResults)
            {
                try
                {
                    flowRow.Payloads?.Decode(flowResults);
                    (flowRow.Reader ?? fallbackReader).CollectMetricValues(flowResults, values, out bool hasUnreplayedSteps);
                    if (values.Count > 0 && !hasUnreplayedSteps)
                        return;
                }
                finally
                {
                    flowRow.Payloads?.Release(flowResults);
                }
            }

            ObjectiveTestResult? summary = ReadSummary(record, getFallbackSummary);
            if (summary != null)
                ObjectiveTestResultMetricCollector.CollectValues(summary, values);
        }

        private static ObjectiveTestResult? ReadSummary(
            ObjectiveTestResultRecord record, Func<ObjectiveTestResultRecord, string?>? getFallbackSummary)
        {
            string? json = getFallbackSummary == null ? record.ObjectiveTestResultJson : getFallbackSummary(record);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                return JsonConvert.DeserializeObject<ObjectiveTestResult>(json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static void WriteRow(TextWriter writer, IEnumerable<string> fields)
        {
            writer.WriteLine(string.Join(",", fields.Select(ObjectiveTestCsvRow.EscapeCsvField)));
        }
    }
}
