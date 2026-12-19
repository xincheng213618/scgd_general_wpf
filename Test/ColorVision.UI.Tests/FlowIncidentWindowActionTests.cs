using ColorVision.Engine.FlowProcessing.Diagnostics;
using SqlSugar;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class FlowIncidentWindowActionTests
{
    [Fact]
    public async Task ClosingTheWindowDoesNotWaitForAnIncidentWriteAndTheWriteStillCommits()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-incident-close-{Guid.NewGuid():N}.db");
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var db = OpenTestDatabase(path);
            int runId = db.Insertable(new FlowRunRecord { RunKey = "close-while-writing" }).ExecuteReturnIdentity();
            long incidentId = db.Insertable(new FlowIncident
            {
                RunRecordId = runId, IncidentKey = "pending-write", State = FlowIncidentStates.Open,
                Kind = "NodeFailure", Severity = "Error", Summary = "Pending incident write",
                DetectedTimeUtc = DateTime.UtcNow,
            }).ExecuteReturnBigIdentity();
            using var service = new FlowIncidentService(db);
            FlowIncidentListItem row = Assert.Single(service.Query().Items);
            db.Aop.OnLogExecuting = (sql, _) =>
            {
                if (!sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                    || !sql.Contains("FlowIncident", StringComparison.Ordinal)) return;
                writing.TrySetResult();
                resumeWrite.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            };

            FlowIncidentManagementWindow window = WpfTestHost.Invoke(() =>
            {
                var created = new FlowIncidentManagementWindow(autoLoad: false);
                typeof(FlowIncidentManagementWindow).GetField("service", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(created, service);
                var grid = Assert.IsType<DataGrid>(created.FindName("IncidentDataGrid"));
                grid.ItemsSource = new[] { row };
                grid.SelectedIndex = 0;
                Assert.IsType<TextBox>(created.FindName("OperatorTextBox")).Text = "test-operator";
                Assert.IsType<TextBox>(created.FindName("ActionNoteTextBox")).Text = "acknowledged while closing";
                var acknowledge = Assert.IsType<Button>(created.FindName("AcknowledgeButton"));
                PumpUntil(() => acknowledge.IsEnabled);
                acknowledge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return created;
            });

            Task? close = null;
            try
            {
                await writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
                close = window.Dispatcher.InvokeAsync(window.Close).Task;
                await close.WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                resumeWrite.TrySetResult();
                if (close != null) await close.WaitAsync(TimeSpan.FromSeconds(5));
                else await window.Dispatcher.InvokeAsync(window.Close).Task;
            }

            using var reader = OpenTestDatabase(path);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            FlowIncident committed;
            do
            {
                committed = reader.Queryable<FlowIncident>().InSingle(incidentId);
                if (committed.State == FlowIncidentStates.Acknowledged) break;
                await Task.Delay(10, timeout.Token);
            } while (true);
            Assert.Equal("test-operator", committed.AcknowledgedOperator);
            Assert.Equal("acknowledged while closing", committed.AcknowledgmentNote);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SqlSugarClient OpenTestDatabase(string databasePath)
    {
        string path = Path.GetFullPath(databasePath);
        string tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        Assert.StartsWith(tempRoot, path, StringComparison.OrdinalIgnoreCase);
        var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
        });
        try
        {
            FlowDiagnosticsMaintenanceGate.RunExclusive(() => FlowDiagnosticsSchemaMigrator.EnsureSchema(db));
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static void PumpUntil(Func<bool> completed)
    {
        var frame = new DispatcherFrame();
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.ApplicationIdle,
            (_, _) => { if (completed() || DateTime.UtcNow >= deadline) frame.Continue = false; }, Dispatcher.CurrentDispatcher);
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(completed(), "Incident window did not finish the requested action.");
    }
}
