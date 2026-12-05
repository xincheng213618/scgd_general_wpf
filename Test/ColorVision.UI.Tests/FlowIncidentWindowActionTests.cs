using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Themes;
using ColorVision.UI;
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

    [Fact]
    public void ConfirmAndCloseButtonsPersistTheSelectedIncidentWithTheEnteredText()
    {
        using var db = OpenTestDatabase();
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
                    noteBox.Text = " draft for target ";
                    grid.SelectedItem = FindRow(otherId);
                    WaitFor(() => acknowledge.IsEnabled && window.DataContext is FlowIncidentDetail other
                        && other.Incident.Id == otherId);
                    Assert.Empty(noteBox.Text);
                    Assert.Equal(" inspector ", operatorBox.Text);

                    noteBox.Text = " draft for other ";
                    grid.SelectedItem = FindRow(targetId);
                    WaitFor(() => acknowledge.IsEnabled && window.DataContext is FlowIncidentDetail target
                        && target.Incident.Id == targetId);
                    Assert.Empty(noteBox.Text);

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

    [Fact]
    public void PaginationKeepsTheAppliedFiltersUntilRefresh()
    {
        using var db = OpenTestDatabase();
        string marker = $"paging-{Guid.NewGuid():N}";
        int runId = db.Insertable(new FlowRunRecord { RunKey = marker }).ExecuteReturnIdentity();
        try
        {
            DateTime now = DateTime.UtcNow.AddHours(1);
            db.Insertable(Enumerable.Range(1, 51).Select(index => new FlowIncident
            {
                RunRecordId = runId, IncidentKey = $"page-{index}", Summary = $"{marker}-{index:00}",
                State = FlowIncidentStates.Open, Kind = "NodeFailure", Severity = "Error", DetectedTimeUtc = now.AddSeconds(index),
            }).ToArray()).ExecuteCommand();

            WpfTestHost.Invoke(() =>
            {
                Exception? error = null;
                var window = new FlowIncidentManagementWindow(autoLoad: false, reportError: (_, exception) => error = exception);
                try
                {
                    var search = Assert.IsType<TextBox>(window.FindName("SearchTextBox"));
                    var refresh = Assert.IsType<Button>(window.FindName("RefreshButton"));
                    var next = Assert.IsType<Button>(window.FindName("NextPageButton"));
                    var previous = Assert.IsType<Button>(window.FindName("PreviousPageButton"));
                    var grid = Assert.IsType<DataGrid>(window.FindName("IncidentDataGrid"));

                    search.Text = marker;
                    refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => error != null || (grid.Items.Count == 50 && next.IsEnabled));
                    Assert.Null(error);

                    search.Text = $"unapplied-{marker}";
                    next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => error != null || (grid.Items.Count == 1 && previous.IsEnabled));
                    Assert.Null(error);
                    Assert.Equal($"{marker}-01", Assert.Single(grid.Items.OfType<FlowIncidentListItem>()).Summary);

                    refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => error != null || grid.Items.Count == 0);
                    Assert.Null(error);
                    Assert.False(previous.IsEnabled);
                    Assert.False(next.IsEnabled);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            db.Deleteable<FlowIncident>().Where(item => item.RunRecordId == runId).ExecuteCommand();
            db.Deleteable<FlowRunRecord>().Where(item => item.Id == runId).ExecuteCommand();
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void OpenRunAnalysisButtonOpensTheSelectedIncidentRunWhenBatchAndSerialAreReused(bool hasBusinessBatch, bool pointsToAttempt)
    {
        using var db = OpenTestDatabase();
        string serial = Guid.NewGuid().ToString("N");
        int? batchId = hasBusinessBatch ? int.MaxValue - 764 : null;
        string nodeId = $"incident-node-{serial}";
        const string selectedReason = "Selected incident failure.";
        const string otherReason = "Newer run failure.";
        DateTime start = new(2026, 10, 3, 8, 0, 0, DateTimeKind.Utc);
        var runIds = new List<int>();
        var nodeRecordIds = new List<int>();
        try
        {
            int selectedRunId = AddFailedRun("selected", start, selectedReason);
            int newerRunId = AddFailedRun("newer", start.AddMinutes(1), otherReason);
            FlowNodeAttempt? selectedAttempt = null;
            if (pointsToAttempt)
            {
                selectedAttempt = AddAttempt(selectedRunId, 1, start);
                AddAttempt(selectedRunId, 2, start.AddSeconds(5));
                AddAttempt(newerRunId, 1, start.AddMinutes(1));
            }
            long incidentId = db.Insertable(new FlowIncident
            {
                RunRecordId = selectedRunId,
                AttemptId = selectedAttempt?.Id,
                NodeId = selectedAttempt?.NodeId,
                IncidentKey = "selected",
                Kind = "NodeFailure",
                Severity = "Error",
                State = FlowIncidentStates.Open,
                Summary = selectedReason,
                DetectedTimeUtc = DateTime.UtcNow.AddDays(1),
            }).ExecuteReturnBigIdentity();

            WpfTestHost.Invoke(() =>
            {
                var resources = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                    .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToList();
                foreach (var resource in resources)
                    Application.Current.Resources.MergedDictionaries.Add(resource);
                FlowIncidentManagementWindow? window = null;
                try
                {
                    Exception? error = null;
                    window = new FlowIncidentManagementWindow(reportError: (_, exception) => error = exception)
                    {
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        Left = -20000,
                    };
                    var grid = Assert.IsType<DataGrid>(window.FindName("IncidentDataGrid"));
                    var open = Assert.IsType<Button>(window.FindName("OpenRunAnalysisButton"));
                    window.Show();
                    PumpUntil(() => error != null || FindIncident() != null);
                    Assert.Null(error);
                    grid.SelectedItem = FindIncident();
                    PumpUntil(() => error != null || (open.IsEnabled && window.DataContext is FlowIncidentDetail detail
                        && detail.Incident.Id == incidentId));
                    Assert.Null(error);

                    open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Null(error);
                    var analysis = Assert.Single(window.OwnedWindows.OfType<FlowExecutionAnalysisWindow>());
                    var frame = Assert.IsType<Frame>(analysis.FindName("AnalysisFrame"));
                    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                    var navigationLoading = typeof(FlowExecutionAnalysisWindow).GetField("_isNavigationLoading", fields)!;
                    PumpUntil(() => frame.Content is Page && !(bool)navigationLoading.GetValue(analysis)!);
                    var session = Assert.IsType<FlowExecutionAnalysisSession>(typeof(FlowExecutionAnalysisWindow)
                        .GetField("_session", fields)!.GetValue(analysis));
                    Assert.Equal(selectedRunId, session.Run?.Id);
                    Assert.Equal(selectedReason, Assert.Single(session.Events).Message);
                    if (selectedAttempt != null)
                    {
                        Assert.IsType<FlowNodeAnalysisPage>(frame.Content);
                        var state = (FlowAnalysisNavigationState?)typeof(FlowExecutionAnalysisWindow).GetField("_currentState", fields)!.GetValue(analysis);
                        Assert.Equal(selectedAttempt.LegacyNodeRecordId, state?.RecordId);
                        Assert.Equal(2, session.Records.Count);
                    }
                    else
                    {
                        var subtitle = Assert.IsType<TextBlock>(analysis.FindName("HeaderSubtitleText"));
                        Assert.Contains(selectedReason, subtitle.Text);
                        Assert.DoesNotContain(otherReason, subtitle.Text);
                    }

                    FlowIncidentListItem? FindIncident() =>
                        grid.Items.OfType<FlowIncidentListItem>().FirstOrDefault(item => item.IncidentId == incidentId);
                }
                finally
                {
                    window?.Close();
                    foreach (var resource in resources)
                        Application.Current.Resources.MergedDictionaries.Remove(resource);
                }
            });
        }
        finally
        {
            foreach (int runId in runIds)
            {
                db.Deleteable<FlowIncident>().Where(item => item.RunRecordId == runId).ExecuteCommand();
                db.Deleteable<FlowExecutionEvent>().Where(item => item.RunRecordId == runId).ExecuteCommand();
                db.Deleteable<FlowNodeAttempt>().Where(item => item.RunRecordId == runId).ExecuteCommand();
                db.Deleteable<FlowRunRecord>().Where(item => item.Id == runId).ExecuteCommand();
            }
            if (nodeRecordIds.Count > 0)
                db.Deleteable<FlowNodeRecord>().Where(item => nodeRecordIds.Contains(item.Id)).ExecuteCommand();
        }

        FlowNodeAttempt AddAttempt(int runId, int number, DateTime time)
        {
            var row = new FlowNodeRecord
            {
                BatchId = batchId ?? 0, SerialNumber = serial, NodeId = nodeId, NodeName = "Inspection", StartTime = time.ToLocalTime(),
                EndTime = time.AddSeconds(1).ToLocalTime(), ElapsedMs = 1000,
            };
            int recordId = db.Insertable(row).ExecuteReturnIdentity();
            nodeRecordIds.Add(recordId);
            var attempt = new FlowNodeAttempt
            {
                RunRecordId = runId, LegacyNodeRecordId = recordId, NodeId = nodeId, InvocationId = $"attempt-{number}",
                AttemptNo = number, StartedTimeUtc = time, CompletedTimeUtc = time.AddSeconds(1),
            };
            attempt.Id = db.Insertable(attempt).ExecuteReturnBigIdentity();
            return attempt;
        }

        int AddFailedRun(string key, DateTime time, string reason)
        {
            int id = db.Insertable(new FlowRunRecord
            {
                BatchId = batchId,
                SerialNumber = serial,
                RunKey = serial + key,
                StartedTimeUtc = time,
                CompletedTime = time,
                Status = FlowStatus.Failed,
            }).ExecuteReturnIdentity();
            runIds.Add(id);
            db.Insertable(new FlowExecutionEvent
            {
                RunRecordId = id,
                SequenceNo = 1,
                EventType = "RunEndedBeforeFinalization",
                OccurredTimeUtc = time,
                Message = reason,
            }).ExecuteCommand();
            return id;
        }
    }

    private static SqlSugarClient OpenTestDatabase(string? databasePath = null)
    {
        string path = Path.GetFullPath(databasePath ?? ConfigService.Instance.GetRequiredService<FlowNodeRecordConfig>().SqliteDbPath);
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
