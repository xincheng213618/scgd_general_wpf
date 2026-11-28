using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.UI;
using SqlSugar;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class FlowIncidentWindowActionTests
{
    [Fact]
    public void ConfirmAndCloseButtonsPersistTheSelectedIncidentWithTheEnteredText()
    {
        string path = Path.GetFullPath(ConfigService.Instance.GetRequiredService<FlowNodeRecordConfig>().SqliteDbPath);
        string tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        Assert.StartsWith(tempRoot, path, StringComparison.OrdinalIgnoreCase);
        using var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
        });
        FlowDiagnosticsMaintenanceGate.RunExclusive(() => FlowDiagnosticsSchemaMigrator.EnsureSchema(db));
        string key = Guid.NewGuid().ToString("N");
        int runId = db.Insertable(new FlowRunRecord { RunKey = key }).ExecuteReturnIdentity();
        try
        {
            long targetId = InsertIncident("target");
            long otherId = InsertIncident("other");
            WpfTestHost.Invoke(() =>
            {
                Exception? error = null;
                var window = new FlowIncidentManagementWindow(reportError: (_, exception) => error = exception);
                try
                {
                    var grid = Assert.IsType<DataGrid>(window.FindName("IncidentDataGrid"));
                    var operatorBox = Assert.IsType<TextBox>(window.FindName("OperatorTextBox"));
                    var noteBox = Assert.IsType<TextBox>(window.FindName("ActionNoteTextBox"));
                    var acknowledge = Assert.IsType<Button>(window.FindName("AcknowledgeButton"));
                    var resolve = Assert.IsType<Button>(window.FindName("ResolveButton"));

                    WaitFor(() => FindRow(targetId) != null);
                    grid.SelectedItem = FindRow(targetId);
                    WaitFor(() => acknowledge.IsEnabled);

                    operatorBox.Text = " inspector ";
                    noteBox.Text = " initial check ";
                    acknowledge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    WaitFor(() => resolve.IsEnabled
                        && window.DataContext is FlowIncidentDetail detail
                        && detail.Incident.Id == targetId
                        && detail.Incident.State == FlowIncidentStates.Acknowledged);
                    Assert.Empty(noteBox.Text);

                    operatorBox.Text = " technician ";
                    noteBox.Text = " replaced cable ";
                    resolve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    WaitFor(() => FindRow(targetId) == null);
                    Assert.Empty(noteBox.Text);
                    Assert.NotNull(FindRow(otherId));

                    FlowIncidentListItem? FindRow(long id) =>
                        grid.Items.OfType<FlowIncidentListItem>().FirstOrDefault(item => item.IncidentId == id);

                    void WaitFor(Func<bool> completed)
                    {
                        PumpUntil(() => error != null || completed());
                        Assert.Null(error);
                    }
                }
                finally
                {
                    window.Close();
                }
            });

            FlowIncident persisted = db.Queryable<FlowIncident>().InSingle(targetId);
            Assert.Equal(FlowIncidentStates.Resolved, persisted.State);
            Assert.Equal("inspector", persisted.AcknowledgedOperator);
            Assert.Equal("initial check", persisted.AcknowledgmentNote);
            Assert.Equal("technician", persisted.OperatorName);
            Assert.Equal("replaced cable", persisted.Resolution);
            Assert.Equal(FlowIncidentStates.Open, db.Queryable<FlowIncident>().InSingle(otherId).State);
        }
        finally
        {
            db.Deleteable<FlowIncident>().Where(item => item.RunRecordId == runId).ExecuteCommand();
            db.Deleteable<FlowRunRecord>().Where(item => item.Id == runId).ExecuteCommand();
        }

        long InsertIncident(string name) => db.Insertable(new FlowIncident
        {
            RunRecordId = runId,
            IncidentKey = name,
            Summary = name,
            State = FlowIncidentStates.Open,
            Kind = "NodeFailure",
            Severity = "Error",
            DetectedTimeUtc = DateTime.UtcNow.AddDays(1),
        }).ExecuteReturnBigIdentity();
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
