using ColorVision.Themes;
using Microsoft.Data.Sqlite;
using ProjectARVRPro.Offline;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace ProjectARVRPro.Tests;

public sealed class HistoryDetailSelectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChangingHistorySelectionWithdrawsOldDetailsUntilNewDetailsLoad(bool combined) => WithHistoryWindowAsync(async (source, window) =>
    {
        var query = new ResultStatisticsQuery { From = source.LatestDate, ToExclusive = source.LatestDate.AddDays(1) };
        IEnumerable<object> rows = combined
            ? source.Statistics.QueryCombinedRecords(query).Rows.Reverse()
            : source.Statistics.QueryRecords(query).Where(row => row.SN.Contains("_L_", StringComparison.Ordinal)).Reverse();
        var records = Assert.IsType<DataGrid>(window.FindName(combined ? "CombinedRecordDataGrid" : "RecordDataGrid"));
        var details = Assert.IsType<DataGrid>(window.FindName(combined ? "CombinedDetailList" : "DetailList"));
        var header = Assert.IsType<TextBlock>(window.FindName(combined ? "CombinedDetailHeader" : "DetailHeader"));
        foreach (object row in rows)
            ((IList)records.ItemsSource).Add(row);
        Assert.Equal(2, records.Items.Count);

        int expectedFlowCount = combined ? 2 : 1;
        bool VisibleDetailsBelongTo(string prefix) => details.Items.Count == expectedFlowCount
            && details.Items.Cast<ProjectARVRReuslt>().All(step => step.SN.StartsWith(prefix, StringComparison.Ordinal));

        records.SelectedIndex = 0;
        await WaitUntilAsync(() => VisibleDetailsBelongTo("A_"));
        details.SelectedIndex = 0;
        var analysis = Assert.Single(details.ContextMenu.Items.OfType<MenuItem>(),
            item => Equals(item.Header, ProjectARVRPro.DisplayText.Get("流程分析"))).Command;
        Assert.True(analysis.CanExecute(null));

        var pending = WithArchiveReadBlocked(source, () =>
        {
            records.SelectedIndex = 1;
            Assert.StartsWith("B", header.Text);
            return (Count: details.Items.Count, Selection: details.SelectedItem, CanAnalyze: analysis.CanExecute(null));
        });

        await WaitUntilAsync(() => VisibleDetailsBelongTo("B_"));
        Assert.Equal(0, pending.Count);
        Assert.Null(pending.Selection);
        Assert.False(pending.CanAnalyze);
        details.SelectedIndex = 0;
        Assert.True(analysis.CanExecute(null));

        records.SelectedItem = null;
        Assert.Empty(details.Items);
        Assert.False(analysis.CanExecute(null));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClosingHistoryWindowDuringResultReadDoesNotOpenOwnedDialog(bool flow) => WithHistoryWindowAsync(async (source, window) =>
    {
        DateTime from = source.LatestDate;
        DateTime toExclusive = from.AddDays(1);
        var records = Assert.IsType<DataGrid>(window.FindName(flow ? "FlowDataGrid" : "RecordDataGrid"));
        object row = flow
            ? source.Statistics.QueryFlowExecutions(new() { From = from, ToExclusive = toExclusive })[0]
            : source.Statistics.QueryRecords(new() { From = from, ToExclusive = toExclusive })[0];
        ((IList)records.ItemsSource).Add(row);
        records.SelectedIndex = 0;
        if (!flow)
        {
            var details = Assert.IsType<DataGrid>(window.FindName("DetailList"));
            await WaitUntilAsync(() => details.Items.Count == 1);
        }

        string member = flow ? "ViewSelectedFlowResultAsync" : "ViewSelectedItemsAsync";
        var viewResult = typeof(CycleTimeStatisticsWindow).GetMethod(member, BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task pending = WithArchiveReadBlocked(source, () =>
        {
            Task reading = Assert.IsAssignableFrom<Task>(viewResult.Invoke(window, null));
            Assert.False(reading.IsCompleted);
            window.Close();
            return reading;
        });

        await pending.WaitAsync(TimeSpan.FromSeconds(5));
    });

    private static async Task WithHistoryWindowAsync(Func<ArvrOfflineDataSource, CycleTimeStatisticsWindow, Task> exercise)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("cv-arvr-history-detail-");
        try
        {
            string path = Path.Combine(root.FullName, "ProjectARVRPro.db");
            SeedArchive(path);
            var source = ArvrOfflineDataSource.Open(path, Path.Combine(root.FullName, "cache"));
            await ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
            {
                var resources = Application.Current.Resources.MergedDictionaries;
                var testDictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                    .Select(path => new ResourceDictionary { Source = new Uri(path, UriKind.RelativeOrAbsolute) }).ToArray();
                foreach (var dictionary in testDictionaries)
                    resources.Add(dictionary);
                try
                {
                    var window = new CycleTimeStatisticsWindow(source);
                    bool closed = false;
                    window.Closed += (_, _) => closed = true;
                    try
                    {
                        await exercise(source, window);
                    }
                    finally
                    {
                        if (!closed)
                            window.Close();
                    }
                }
                finally
                {
                    foreach (var dictionary in testDictionaries)
                        resources.Remove(dictionary);
                }
            });
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static T WithArchiveReadBlocked<T>(ArvrOfflineDataSource source, Func<T> action)
    {
        using var writer = OpenDatabase(source.ProjectDatabasePath);
        using var command = writer.CreateCommand();
        command.CommandText = "BEGIN EXCLUSIVE;";
        command.ExecuteNonQuery();
        try
        {
            return action();
        }
        finally
        {
            command.CommandText = "ROLLBACK;";
            command.ExecuteNonQuery();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static SqliteConnection OpenDatabase(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static void SeedArchive(string path)
    {
        using var db = OpenDatabase(path);
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE ObjectiveTestResultRecord (Id INTEGER PRIMARY KEY, SN TEXT, ResultId INTEGER, BatchId INTEGER, CreateTime TEXT, UpdateTime TEXT, TotalResult INTEGER);
            CREATE TABLE ARVRReuslt (Id INTEGER PRIMARY KEY, SN TEXT, BatchId INTEGER, Model TEXT, CreateTime TEXT, RunTime INTEGER, Result INTEGER);
            INSERT INTO ObjectiveTestResultRecord VALUES
              (1, 'A_L_120000', 1, 7, '2026-11-29 12:00:00', '2026-11-29 12:00:20', 1),
              (2, 'A_R_120030', 2, 8, '2026-11-29 12:00:30', '2026-11-29 12:00:50', 1),
              (3, 'B_L_130000', 3, 9, '2026-11-29 13:00:00', '2026-11-29 13:00:20', 1),
              (4, 'B_R_130030', 4, 10, '2026-11-29 13:00:30', '2026-11-29 13:00:50', 1);
            INSERT INTO ARVRReuslt VALUES
              (1, 'A_L_120000', 7, 'A-left', '2026-11-29 12:00:10', 2000, 1),
              (2, 'A_R_120030', 8, 'A-right', '2026-11-29 12:00:40', 5000, 1),
              (3, 'B_L_130000', 9, 'B-left', '2026-11-29 13:00:10', 3300, 1),
              (4, 'B_R_130030', 10, 'B-right', '2026-11-29 13:00:40', 4400, 1);
            ALTER TABLE ObjectiveTestResultRecord ADD COLUMN ObjectiveTestResultJson TEXT;
            ALTER TABLE ARVRReuslt ADD COLUMN ViewResultJson TEXT;
            UPDATE ObjectiveTestResultRecord SET ObjectiveTestResultJson = '{"TotalResult":true}';
            UPDATE ARVRReuslt SET ViewResultJson = '{"TotalResult":true}';
            """;
        command.ExecuteNonQuery();
    }
}
