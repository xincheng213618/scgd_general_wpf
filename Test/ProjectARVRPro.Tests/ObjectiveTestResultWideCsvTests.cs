using Newtonsoft.Json;
using ProjectARVRPro.Process;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;

namespace ProjectARVRPro.Tests;

public sealed class ObjectiveTestResultWideCsvTests
{
    [Fact]
    public void PreservesBlankWideRowsBeforeAndAfterPartiallyPopulatedMeasurements()
    {
        const int metricCount = 1_024;
        DateTime start = new(2026, 8, 9, 10, 11, 12, 123);
        string full = Summary(Enumerable.Range(0, metricCount)
            .Select(index => new ObjectiveTestItem { Name = $"P{index}", Value = index }));
        string partial = Summary([new ObjectiveTestItem { Name = "P1023", TestValue = "tail \"quoted\", end" }]);
        ObjectiveTestResultRecord[] records =
        [
            Record("SN,0", "{}"),
            Record("SN-1", full),
            Record("SN-2", partial),
            Record("SN-3", "{bad json"),
        ];

        string path = Path.Combine(Path.GetTempPath(), $"cv-arvr-wide-csv-{Guid.NewGuid():N}.csv");
        try
        {
            ObjectiveTestResultBatchCsvExporter.ExportToCsv(records, path);

            byte[] bytes = File.ReadAllBytes(path);
            Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            Assert.Equal(5, lines.Length);
            Assert.Equal(metricCount + 3, lines[0].Split(',').Length);
            Assert.EndsWith(",Grid_P1023", lines[0], StringComparison.Ordinal);
            const string times = ",2026-08-09 10:11:12.123,2026-08-09 10:11:14.123";
            string emptyMetrics = new(',', metricCount);
            Assert.Equal("\"SN,0\"" + times + emptyMetrics, lines[1]);
            Assert.Equal("SN-2" + times + emptyMetrics + "\"tail \"\"quoted\"\", end\"", lines[3]);
            Assert.Equal("SN-3" + times + emptyMetrics, lines[4]);
        }
        finally
        {
            File.Delete(path);
        }

        ObjectiveTestResultRecord Record(string sn, string json) => new()
        {
            SN = sn, CreateTime = start, UpdateTime = start.AddSeconds(2), ObjectiveTestResultJson = json,
        };

        static string Summary(IEnumerable<ObjectiveTestItem> items)
        {
            var result = new ObjectiveTestResult();
            result.DynamicTestResults["Grid"] = new ObservableCollection<ObjectiveTestItem>(items);
            return JsonConvert.SerializeObject(result);
        }
    }
}
