using ColorVision.Scheduler;
using System.Globalization;

namespace ColorVision.UI.Tests;

public sealed class SchedulerTaskExporterTests
{
    [Fact]
    public void ReportExportsLifetimeTotalsThatExceedInt32AcrossTasks()
    {
        SchedulerInfo[] tasks = Enumerable.Range(1, 3).Select(index => new SchedulerInfo
        {
            JobName = $"test-{index}",
            GroupName = "test",
            RunCount = 2_000_000_000,
            SuccessCount = 1_000_000_000,
            FailureCount = 1_000_000_000,
        }).ToArray();

        string report = SchedulerTaskExporter.Report(tasks);

        string half = 50d.ToString("F2", CultureInfo.CurrentCulture);
        Assert.Contains("总执行次数: 6000000000", report, StringComparison.Ordinal);
        Assert.Contains($"成功次数: 3000000000 ({half}%)", report, StringComparison.Ordinal);
        Assert.Contains($"失败次数: 3000000000 ({half}%)", report, StringComparison.Ordinal);
        Assert.Contains("【test-3】(test)", report, StringComparison.Ordinal);
    }
}
