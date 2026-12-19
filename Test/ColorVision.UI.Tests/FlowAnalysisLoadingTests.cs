using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Themes;
using ColorVision.UI;
using FlowEngineLib;
using Microsoft.Data.Sqlite;
using SqlSugar;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class FlowAnalysisLoadingTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ColorVision-AnalysisLoading-").FullName;

    [Fact]
    public void CurrentPageLoadsBeforeHistoryAndChartAndCanNavigateWhenReady()
    {
        string path = CreateDatabase();
        byte[] before = File.ReadAllBytes(path);
        WithWindow(path, window =>
        {
            bool currentLoaded = false, navigationPending = false, chartPending = false;
            var frame = (Frame)window.FindName("AnalysisFrame");
            frame.Navigated += (_, e) =>
            {
                if (e.Content is FlowExecutionOverviewPage page)
                    page.Loaded += (_, _) =>
                    {
                        if (currentLoaded) return;
                        currentLoaded = true;
                        navigationPending = Field<bool>(window, "_isNavigationLoading");
                        chartPending = ((ContentControl)page.FindName("TimelineHost")).Content == null;
                    };
            };
            window.Show();
            PumpUntil(() => currentLoaded && !Field<bool>(window, "_isNavigationLoading"));
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Button>(window.FindName("MaintenanceButton")).Visibility);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<MenuItem>(window.FindName("DatabaseCleanupMenuItem")).Visibility);
            var incidents = Assert.IsType<Button>(window.FindName("IncidentRecordsButton"));
            Assert.Equal(Visibility.Collapsed, incidents.Visibility);
            incidents.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(window.OwnedWindows.OfType<FlowIncidentManagementWindow>());
            Assert.True(navigationPending);
            Assert.True(chartPending);
            Assert.Equal("second", Field<FlowExecutionAnalysisSession>(window, "_session").SerialNumber);
            Assert.Single(Field<FlowExecutionAnalysisSession>(window, "_session").Records);
            var page = Assert.IsType<FlowExecutionOverviewPage>(frame.Content);
            PumpUntil(() => ((ContentControl)page.FindName("TimelineHost")).Content is ScottPlot.WPF.WpfPlot);
            var plot = (ScottPlot.WPF.WpfPlot)((ContentControl)page.FindName("TimelineHost")).Content;
            var panes = (FlowAnalysisPanes)page.FindName("OverviewPanes");
            if (panes.IsCompact) ((RadioButton)panes.Template.FindName("SecondaryTab", panes)).IsChecked = true;
            PumpUntil(() => plot.ActualWidth > 0 && plot.ActualHeight > 0);
            var previous = (Button)window.FindName("PreviousSameFlowRunButton");
            Assert.True(previous.IsEnabled);
            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Field<FlowExecutionAnalysisSession>(window, "_session").SerialNumber == "first"
                && !Field<bool>(window, "_isNavigationLoading"));
            Assert.Equal(100, Field<FlowExecutionAnalysisSession>(window, "_session").BatchId);
            Assert.True(((Button)window.FindName("NextSameFlowRunButton")).IsEnabled);
        });
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void CompactTimelineScrollsToLastNodeWithoutLosingTimeAxis()
    {
        string path = CreateDatabase();
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            var first = db.Queryable<FlowNodeRecord>().Where(item => item.BatchId == 101).First();
            db.Insertable(Enumerable.Range(1, 38).Select(i => new FlowNodeRecord
            {
                BatchId = first.BatchId, SerialNumber = first.SerialNumber, NodeId = $"step-{i}", NodeName = $"Step {i}",
                StartTime = first.StartTime.AddMilliseconds(i * 20), EndTime = first.StartTime.AddMilliseconds(i * 20 + 10), ElapsedMs = 10,
            }).ToList()).ExecuteCommand();
        }

        WithWindow(path, window =>
        {
            var frame = (Frame)window.FindName("AnalysisFrame");
            window.Show();
            window.Width = 800;
            window.Height = 550;
            PumpUntil(() => frame.Content is FlowExecutionOverviewPage && !Field<bool>(window, "_isNavigationLoading"));
            var overview = Assert.IsType<FlowExecutionOverviewPage>(frame.Content);
            var panes = (FlowAnalysisPanes)overview.FindName("OverviewPanes");
            var scroll = (System.Windows.Controls.Primitives.ScrollBar)overview.FindName("TimelineScroll");
            var host = (ContentControl)overview.FindName("TimelineHost");
            ((RadioButton)panes.Template.FindName("SecondaryTab", panes)).IsChecked = true;
            PumpUntil(() => scroll.IsVisible && scroll.Maximum > 0 && host.ActualHeight > 0);
            var plot = Assert.IsType<ScottPlot.WPF.WpfPlot>(host.Content).Plot;
            var first = plot.Axes.GetLimits();
            scroll.Value = scroll.Maximum;
            var last = plot.Axes.GetLimits();
            Assert.Equal(first.Left, last.Left);
            Assert.Equal(first.Right, last.Right);
            Assert.True(first.Bottom > last.Bottom);
            Assert.InRange(0d, last.Bottom, last.Top);
        });
    }

    [Fact]
    public void AnalysisKeepsTheSelectedFailureAndPayloadWhenResizingBetweenTabsAndColumns()
    {
        string path = CreateDatabase();
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            var node = db.Queryable<FlowNodeRecord>().Where(item => item.BatchId == 101).First();
            for (int index = 0; index < 64; index++)
            {
                bool failed = index == 63;
                int id = db.Insertable(new FlowNodeMessage
                {
                    BatchId = node.BatchId, SerialNumber = node.SerialNumber, NodeRecordId = node.Id,
                    NodeId = node.NodeId, NodeName = node.NodeName, EventName = failed ? "GetData" : "Connect",
                    SendTime = node.StartTime.AddMilliseconds(index * 10),
                    State = failed ? FlowMessageState.Fail : FlowMessageState.Success,
                    StatusMessage = failed ? "Camera unavailable" : "OK",
                }).ExecuteReturnIdentity();
                if (failed) FlowNodeMessagePayloadStorage.SaveSendPayload(db, id, "request");
            }
        }

        WithWindow(path, window =>
        {
            var frame = (Frame)window.FindName("AnalysisFrame");
            window.Show();
            window.Width = 800;
            window.Height = 550;
            PumpUntil(() => frame.Content is FlowExecutionOverviewPage && !Field<bool>(window, "_isNavigationLoading"));
            var workspace = (ScrollViewer)window.FindName("Workspace");
            Assert.True(window.MinWidth <= 800 && window.MinHeight <= 550);
            Assert.Equal(0, workspace.ScrollableWidth);
            Assert.Equal(0, workspace.ScrollableHeight);
            var overview = Assert.IsType<FlowExecutionOverviewPage>(frame.Content);
            ((Button)overview.FindName("IssueButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => frame.Content is FlowMessageAnalysisPage);
            var messages = Assert.IsType<FlowMessageAnalysisPage>(frame.Content);
            var trace = (ListView)messages.FindName("MessageListView");
            Assert.Equal("GetData", Assert.IsType<FlowNodeMessage>(trace.SelectedItem).EventName);
            PumpUntil(() => ((TextBox)messages.FindName("SendPayloadTextBox")).ActualHeight > 0);
            var messagePanes = (FlowAnalysisPanes)messages.FindName("MessagePanes");
            ((RadioButton)messagePanes.Template.FindName("PrimaryTab", messagePanes)).IsChecked = true;
            PumpUntil(() => trace.IsVisible && trace.ItemContainerGenerator.ContainerFromItem(trace.SelectedItem) is ListViewItem);
            Assert.Equal(63, trace.SelectedIndex);
            ((Button)messages.FindName("OpenNodeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => frame.Content is FlowNodeAnalysisPage);
            var page = Assert.IsType<FlowNodeAnalysisPage>(frame.Content);
            var list = (ListView)page.FindName("MessageListView");
            var send = (TextBox)page.FindName("SendPayloadTextBox");
            var history = (ListView)page.FindName("NodeHistoryListView");
            var panes = (FlowAnalysisPanes)page.FindName("NodePanes");
            PumpUntil(() => send.Text == "request" && history.Items.Count > 0 && send.ActualHeight > 0);
            Assert.Equal("Camera unavailable", ((TextBox)page.FindName("IssueReasonText")).Text);
            Assert.True(panes.IsCompact);
            Assert.Equal(0, workspace.ScrollableWidth);
            Assert.Equal(0, workspace.ScrollableHeight);
            var selected = list.SelectedItem;
            ((RadioButton)panes.Template.FindName("SecondaryTab", panes)).IsChecked = true;
            PumpUntil(() => history.IsVisible && history.ActualHeight > 0 && !list.IsVisible);
            window.Width = 1480;
            window.Height = 900;
            PumpUntil(() => !panes.IsCompact && history.IsVisible && list.IsVisible);
            Assert.Same(selected, list.SelectedItem);
            Assert.Equal("request", send.Text);
            Assert.Equal(Visibility.Collapsed, ((MenuItem)window.FindName("ClearCurrentNodeMenuItem")).Visibility);
        });
    }

    [Fact]
    public void LocalAnalysisReusesTheIncidentListEvenWhenTheSelectedFlowHasNoRuns()
    {
        string path = ConfigService.Instance.GetRequiredService<FlowNodeRecordConfig>().SqliteDbPath;
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        WithWindow(path, window =>
        {
            window.Show();
            PumpUntil(() => !Field<bool>(window, "_isLoading"));
            var incidents = Assert.IsType<Button>(window.FindName("IncidentRecordsButton"));
            Assert.True(incidents.IsVisible);
            incidents.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var list = Assert.Single(window.OwnedWindows.OfType<FlowIncidentManagementWindow>());
            PumpUntil(() => !Field<bool>(list, "isBusy"));
            Assert.NotNull(Assert.IsType<DataGrid>(list.FindName("IncidentDataGrid")).ItemsSource);
            incidents.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(list, Assert.Single(window.OwnedWindows.OfType<FlowIncidentManagementWindow>()));
        }, () => new FlowExecutionAnalysisWindow(new FlowIdentity(0, Guid.NewGuid().ToString("N"), "No runs"), _ => false));
    }

    [Fact]
    public void SameFlowNavigationKeepsTheOpenedTemplateWhenAnotherTemplateReusesItsSerial()
    {
        string path = CreateDatabase();
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            DateTime time = new(2026, 10, 3, 8, 2, 0);
            db.Insertable(new FlowRunRecord { BatchId = 102, SerialNumber = "second", TemplateId = 2, FlowKey = "other-flow", RunKey = "other-run", StartedTimeUtc = time, CompletedTime = time.AddSeconds(1) }).ExecuteCommand();
            db.Insertable(new FlowNodeRecord { BatchId = 102, SerialNumber = "second", NodeId = "node", StartTime = time }).ExecuteCommand();
        }
        byte[] before = File.ReadAllBytes(path);

        WithWindow(path, window =>
        {
            window.Show();
            PumpUntil(() => Field<FlowExecutionAnalysisSession>(window, "_session")?.BatchId == 101 && !Field<bool>(window, "_isNavigationLoading"));

            Assert.Equal("flow", Field<FlowExecutionAnalysisSession>(window, "_session").Run?.FlowKey);
            Assert.Equal(new[] { 100, 101 }, Field<IReadOnlyList<FlowRunNavigationItem>>(window, "_sameFlowRuns").Select(run => run.BatchId));
            Assert.True(((Button)window.FindName("PreviousSameFlowRunButton")).IsEnabled);
        });
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void IncidentAnalysisWithMissingSerialKeepsTheExplicitBatchAndBlankSerial()
    {
        string path = CreateDatabase();
        const int requestedBatch = 201;
        const string nodeId = "incident-node";
        const string reusedSerial = "other-run";
        var run = new FlowRunRecord { BatchId = requestedBatch, FlowKey = "incident-flow", RunKey = "incident", SerialNumber = null };
        int expectedNodeRecordId;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            var start = new DateTime(2026, 10, 4, 8, 0, 0);
            db.Insertable(run).ExecuteCommand();
            expectedNodeRecordId = AddNode(requestedBatch, null, start);
            AddNode(requestedBatch, reusedSerial, start.AddMinutes(1));
            AddNode(requestedBatch + 1, reusedSerial, start.AddMinutes(2));

            int AddNode(int batchId, string? serial, DateTime time) => db.Insertable(new FlowNodeRecord
            {
                BatchId = batchId,
                SerialNumber = serial!,
                NodeId = nodeId,
                NodeName = "Camera",
                StartTime = time,
                EndTime = time.AddSeconds(1),
            }).ExecuteReturnIdentity();
        }

        WithWindow(path, window =>
        {
            window.Show();
            PumpUntil(() => Field<FlowExecutionAnalysisSession>(window, "_session") != null
                && !Field<bool>(window, "_isNavigationLoading"));

            var session = Field<FlowExecutionAnalysisSession>(window, "_session");
            Assert.Equal(requestedBatch, session.BatchId);
            Assert.Equal(string.Empty, session.SerialNumber);
            Assert.Equal("incident", session.Run?.RunKey);
            Assert.Equal(expectedNodeRecordId, Assert.Single(session.Records).Id);
            var selected = Field<FlowAnalysisNavigationState?>(window, "_currentState");
            Assert.NotNull(selected);
            Assert.Equal(FlowAnalysisPageKind.Node, selected.Value.PageKind);
            Assert.Equal(expectedNodeRecordId, selected.Value.RecordId);
        }, () => new FlowExecutionAnalysisWindow(requestedBatch, run.SerialNumber, nodeId, new FlowAnalysisDataSource(path, "Read-only test")));
    }

    [Theory]
    [InlineData("reused-product", true)]
    [InlineData("\t\u3000", false)]
    public void BatchAnalysisSeparatesReusedRunsBeforeRefresh(string serial, bool latestHasNode)
    {
        string path = CreateDatabase();
        const int batch = 203;
        DateTime start = new(2026, 10, 4, 8, 0, 0, DateTimeKind.Local);
        int olderRunId, newestRunId;
        int[] olderNodeIds, newestNodeIds;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            olderRunId = AddRun("older-batch-run", start);
            newestRunId = AddRun("newest-batch-run", start.AddMinutes(1));
            olderNodeIds = [AddNode(start, serial, olderRunId), AddNode(start, serial, olderRunId)];
            newestNodeIds = latestHasNode ? [AddNode(start.AddMinutes(1), serial, newestRunId)] : [];
            AddNode(start.AddSeconds(-30), "unrelated-serial", null);
            db.Insertable(new FlowNodeMessage
            {
                BatchId = batch, SerialNumber = serial, NodeId = "camera", SendTime = start,
            }).ExecuteCommand();

            int AddRun(string key, DateTime time)
            {
                int id = db.Insertable(new FlowRunRecord
                {
                    BatchId = batch, SerialNumber = serial, FlowKey = "batch-flow", RunKey = key,
                    StartedTimeUtc = time.ToUniversalTime(), CompletedTime = time.AddSeconds(1), Status = FlowStatus.Completed,
                }).ExecuteReturnIdentity();
                db.Insertable(new FlowExecutionEvent { RunRecordId = id, EventKey = key, Message = key, OccurredTimeUtc = time.ToUniversalTime() })
                    .ExecuteCommand();
                return id;
            }

            int AddNode(DateTime time, string nodeSerial, int? runId)
            {
                int id = db.Insertable(new FlowNodeRecord
                {
                    BatchId = batch, SerialNumber = nodeSerial, NodeId = "camera", StartTime = time, EndTime = time.AddSeconds(1),
                }).ExecuteReturnIdentity();
                if (runId.HasValue)
                    db.Insertable(new FlowNodeAttempt
                    {
                        RunRecordId = runId.Value, LegacyNodeRecordId = id, NodeId = "camera", InvocationId = $"camera-{id}",
                        AttemptNo = 1, StartedTimeUtc = time.ToUniversalTime(),
                    }).ExecuteCommand();
                db.Insertable(new FlowNodeMessage
                {
                    BatchId = batch, SerialNumber = nodeSerial, NodeId = "camera", NodeRecordId = id, SendTime = time,
                }).ExecuteCommand();
                return id;
            }
        }

        byte[] before = File.ReadAllBytes(path);
        var source = new FlowAnalysisDataSource(path);
        var direct = source.GetRunDetails(batch, serial);
        Assert.Equal(newestRunId, direct.Run?.Id);
        Assert.Equal(newestNodeIds, direct.Records.Select(item => item.Id));

        WithWindow(path, window =>
        {
            var previous = Assert.IsType<Button>(window.FindName("PreviousRunButton"));
            var next = Assert.IsType<Button>(window.FindName("NextRunButton"));
            window.Show();
            AssertRun(newestRunId, newestNodeIds, "newest-batch-run");
            Assert.IsType<Button>(window.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertRun(newestRunId, newestNodeIds, "newest-batch-run");
            Assert.True(previous.IsEnabled);
            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertRun(olderRunId, olderNodeIds, "older-batch-run");
            Assert.True(next.IsEnabled);

            void AssertRun(int id, int[] nodeIds, string key)
            {
                PumpUntil(() => Field<FlowExecutionAnalysisSession?>(window, "_session")?.Run?.Id == id
                    && !Field<bool>(window, "_isNavigationLoading"));
                var session = Field<FlowExecutionAnalysisSession>(window, "_session");
                Assert.Equal(key, Assert.Single(session.Events).Message);
                Assert.Equal(nodeIds, session.Records.Select(item => item.Id));
                Assert.Equal(nodeIds.Select(id => (int?)id), session.Messages.Select(item => item.NodeRecordId));
            }
        }, () => new FlowExecutionAnalysisWindow(path, "Read-only test", batch, serial));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("FlowNodeAttempt", null, false)]
    [InlineData("FlowNodeAttempt", "legacy_node_record_id", false)]
    [InlineData("FlowNodeMessage", null, true)]
    [InlineData("FlowNodeMessage", "node_record_id", true)]
    public void ExactSharedRunToleratesMissingOfflineOwnershipSchema(string table, string? column, bool canReadNode)
    {
        string path = CreateDatabase();
        const int batch = 205;
        const string serial = "partial-ownership-schema";
        DateTime time = new(2026, 10, 4, 8, 0, 0, DateTimeKind.Local);
        int requestedRun, requestedNode;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            (requestedRun, requestedNode) = AddRun("requested", time);
            AddRun("unrelated", time.AddSeconds(1));
            db.Ado.ExecuteCommand(column == null ? $"DROP TABLE [{table}]" : $"ALTER TABLE [{table}] DROP COLUMN [{column}]");

            (int RunId, int NodeId) AddRun(string key, DateTime started)
            {
                int runId = db.Insertable(new FlowRunRecord
                {
                    BatchId = batch, SerialNumber = serial, RunKey = key,
                    StartedTimeUtc = started.ToUniversalTime(), CompletedTime = started.AddMilliseconds(100), Status = FlowStatus.Completed,
                }).ExecuteReturnIdentity();
                int nodeId = db.Insertable(new FlowNodeRecord
                {
                    BatchId = batch, SerialNumber = serial, NodeId = "camera", StartTime = started,
                }).ExecuteReturnIdentity();
                db.Insertable(new FlowNodeAttempt
                {
                    RunRecordId = runId, LegacyNodeRecordId = nodeId, NodeId = "camera", InvocationId = key,
                    AttemptNo = 1, StartedTimeUtc = started.ToUniversalTime(),
                }).ExecuteCommand();
                db.Insertable(new FlowNodeMessage
                {
                    BatchId = batch, SerialNumber = serial, NodeRecordId = nodeId, SendTime = started,
                }).ExecuteCommand();
                return (runId, nodeId);
            }
        }

        byte[] before = File.ReadAllBytes(path);
        var details = new FlowAnalysisDataSource(path).GetRunDetails(batch, serial, requestedRun);

        Assert.Equal(requestedRun, details.Run?.Id);
        Assert.Equal(canReadNode ? new[] { requestedNode } : Array.Empty<int>(), details.Records.Select(item => item.Id));
        Assert.Empty(details.Messages);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void LatestNodeFallbackKeepsUnbatchedJournalRunsWithReusedSerialsSeparate()
    {
        string path = CreateDatabase();
        const string serial = "unbatched-reused";
        DateTime start = new(2026, 10, 4, 9, 0, 0, DateTimeKind.Local);
        int latestRunId, latestNodeId;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            db.Insertable(new FlowRunRecord { SerialNumber = serial, FlowKey = "legacy-flow", CompletedTime = start }).ExecuteCommand();
            AddRun("older", start.AddMinutes(1));
            (latestRunId, latestNodeId) = AddRun("current", start.AddMinutes(2));

            (int RunId, int NodeId) AddRun(string key, DateTime time)
            {
                int runId = db.Insertable(new FlowRunRecord
                {
                    SerialNumber = serial, FlowKey = "unbatched-flow", RunKey = key,
                    StartedTimeUtc = time.ToUniversalTime(), CompletedTime = time, Status = FlowStatus.Runing,
                }).ExecuteReturnIdentity();
                DateTime nodeTime = time.AddSeconds(1);
                int nodeId = db.Insertable(new FlowNodeRecord
                {
                    BatchId = 0, SerialNumber = serial, NodeId = "camera", StartTime = nodeTime,
                }).ExecuteReturnIdentity();
                db.Insertable(new FlowNodeAttempt
                {
                    RunRecordId = runId, LegacyNodeRecordId = nodeId, NodeId = "camera", InvocationId = key,
                    AttemptNo = 1, StartedTimeUtc = nodeTime.ToUniversalTime(),
                }).ExecuteCommand();
                db.Insertable(new FlowNodeMessage
                {
                    BatchId = 0, SerialNumber = serial, NodeId = "camera", NodeRecordId = nodeId, SendTime = nodeTime,
                }).ExecuteCommand();
                db.Insertable(new FlowExecutionEvent
                {
                    RunRecordId = runId, EventKey = key, Message = key, OccurredTimeUtc = nodeTime.ToUniversalTime(),
                }).ExecuteCommand();
                return (runId, nodeId);
            }
        }

        byte[] before = File.ReadAllBytes(path);
        var source = new FlowAnalysisDataSource(path, "Offline journal");
        WithWindow(path, window =>
        {
            window.Show();
            PumpUntil(() => Field<FlowExecutionAnalysisSession?>(window, "_session")?.SerialNumber == serial
                && !Field<bool>(window, "_isNavigationLoading"));

            var session = Field<FlowExecutionAnalysisSession>(window, "_session");
            Assert.Equal(latestRunId, session.Run?.Id);
            Assert.Equal(latestNodeId, Assert.Single(session.Records).Id);
            Assert.Equal(latestNodeId, Assert.Single(session.Messages).NodeRecordId);
            Assert.Equal("current", Assert.Single(session.Events).Message);
        }, () => new FlowExecutionAnalysisWindow(_ => false, source));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("failed", "失败", "Preprocessing did not initialize.")]
    [InlineData("canceled", "已取消", null)]
    [InlineData("timed-out", "已超时", null)]
    [InlineData("missing", "该批次可能来自旧版本，或没有执行到可记录节点。", null)]
    public void EmptyNodePageUsesOnlyTheSelectedRunsRecordedTerminalFailure(string serial, string descriptionKey, string? reason)
    {
        string path = CreateDatabase();
        const int batchId = 212;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            AddRun("failed", FlowStatus.Failed, "Preprocessing did not initialize.");
            AddRun("canceled", FlowStatus.Canceled);
            AddRun("timed-out", FlowStatus.OverTime);
            AddRun("other-run", FlowStatus.Failed, "A different run failed.");

            void AddRun(string runSerial, FlowStatus status, string? recordedReason = null)
            {
                int runId = db.Insertable(new FlowRunRecord
                {
                    BatchId = batchId,
                    SerialNumber = runSerial,
                    RunKey = runSerial,
                    Status = status,
                }).ExecuteReturnIdentity();
                if (recordedReason != null)
                {
                    db.Insertable(new FlowExecutionEvent
                    {
                        RunRecordId = runId,
                        SequenceNo = 1,
                        EventType = "RunEndedBeforeFinalization",
                        Message = recordedReason,
                        OccurredTimeUtc = new DateTime(2026, 10, 4, 8, 0, 0, DateTimeKind.Utc),
                    }).ExecuteCommand();
                }
            }
        }

        WithWindow(path, window =>
        {
            var frame = Assert.IsType<Frame>(window.FindName("AnalysisFrame"));
            window.Show();
            string expected = EngineLocalization.Get(descriptionKey);
            if (reason != null)
                expected += $" · {reason}";
            PumpUntil(() => frame.Content is DependencyObject content && StatusTexts(content).Contains(expected));
        }, () => new FlowExecutionAnalysisWindow(path, "Read-only test", batchId, serial));
    }

    private static IEnumerable<string> StatusTexts(DependencyObject content)
    {
        if (content is TextBlock text) yield return text.Text;
        foreach (DependencyObject child in LogicalTreeHelper.GetChildren(content).OfType<DependencyObject>())
        {
            foreach (string value in StatusTexts(child))
                yield return value;
        }
    }

    [Fact]
    public void TemplateAnalysisOpensTheLatestOwnedFailureAndNavigatesBackToIt()
    {
        string path = CreateDatabase();
        const int failedBatch = 102;
        const string sharedSerial = "reused";
        const string failureReason = "Template preprocessing failed.";
        int failedRunId;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            DateTime start = new(2026, 10, 3, 8, 2, 0);
            failedRunId = AddFailedRun(failedBatch, sharedSerial, "flow", start, failureReason);
            int unrelatedRunId = AddFailedRun(failedBatch, sharedSerial, "other-flow", start.AddMinutes(1), "Unrelated failure.");
            AddFailedRun(null, "legacy-without-nodes", "flow", start.AddMinutes(2), "Unlinked legacy failure.");

            int unrelatedNodeId = db.Insertable(new FlowNodeRecord
            {
                BatchId = failedBatch, SerialNumber = sharedSerial, NodeId = "node", StartTime = start.AddMinutes(1),
            }).ExecuteReturnIdentity();
            db.Insertable(new FlowNodeAttempt
            {
                RunRecordId = unrelatedRunId, LegacyNodeRecordId = unrelatedNodeId, NodeId = "node", InvocationId = "unrelated",
                AttemptNo = 1, StartedTimeUtc = start.AddMinutes(1),
            }).ExecuteCommand();
            db.Insertable(new FlowNodeMessage
            {
                BatchId = failedBatch, SerialNumber = sharedSerial, NodeRecordId = unrelatedNodeId, NodeId = "node", SendTime = start.AddMinutes(1),
            }).ExecuteCommand();

            int AddFailedRun(int? batchId, string serial, string flowKey, DateTime time, string reason)
            {
                int runId = db.Insertable(new FlowRunRecord
                {
                    BatchId = batchId, SerialNumber = serial, TemplateId = 1, FlowKey = flowKey, RunKey = flowKey + serial,
                    Status = FlowStatus.Failed, StartedTimeUtc = batchId.HasValue ? time : null, CompletedTime = time.AddSeconds(1),
                }).ExecuteReturnIdentity();
                db.Insertable(new FlowExecutionEvent
                {
                    RunRecordId = runId, EventType = "RunEndedBeforeFinalization", SequenceNo = 1,
                    Message = reason, OccurredTimeUtc = time.AddSeconds(1),
                }).ExecuteCommand();
                return runId;
            }
        }
        byte[] before = File.ReadAllBytes(path);

        WithWindow(path, window =>
        {
            var frame = Assert.IsType<Frame>(window.FindName("AnalysisFrame"));
            var previous = Assert.IsType<Button>(window.FindName("PreviousSameFlowRunButton"));
            var next = Assert.IsType<Button>(window.FindName("NextSameFlowRunButton"));
            window.Show();
            WaitForRun(failedBatch);
            AssertFailure();
            Assert.Equal(new[] { 100, 101, failedBatch }, Field<IReadOnlyList<FlowRunNavigationItem>>(window, "_sameFlowRuns").Select(run => run.BatchId));
            Assert.True(previous.IsEnabled);
            Assert.False(next.IsEnabled);
            Assert.True(Assert.IsType<Button>(window.FindName("PreviousRunButton")).IsEnabled);

            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitForRun(101);
            Assert.IsType<FlowExecutionOverviewPage>(frame.Content);
            Assert.True(next.IsEnabled);

            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitForRun(failedBatch);
            AssertFailure();

            void WaitForRun(int batchId) => PumpUntil(() =>
                Field<FlowExecutionAnalysisSession>(window, "_session")?.BatchId == batchId
                && !Field<bool>(window, "_isNavigationLoading"));

            void AssertFailure()
            {
                var session = Field<FlowExecutionAnalysisSession>(window, "_session");
                Assert.Equal(failedRunId, session.Run?.Id);
                Assert.Empty(session.Records);
                Assert.Empty(session.Messages);
                Assert.Equal(failureReason, Assert.Single(session.Events).Message);
                var page = Assert.IsType<Page>(frame.Content);
                Assert.Contains(StatusTexts(page), text => text.Contains(failureReason, StringComparison.Ordinal));
            }
        }, () => new FlowExecutionAnalysisWindow(new FlowIdentity(1, "flow", "Test flow"), _ => false,
            new FlowAnalysisDataSource(path, "Read-only test")));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task ConcurrentOfflineBatchDetailsKeepMessageAndEventOrderWithoutLoadingPayloads()
    {
        string path = CreateDatabase();
        using (var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False",
            DbType = DbType.Sqlite,
        }))
        {
            FlowRunRecord run = db.Queryable<FlowRunRecord>().Where(item => item.BatchId == 101).First();
            DateTime time = new(2026, 10, 3, 8, 1, 0);
            foreach (int sequence in new[] { 2, 1 })
            {
                int messageId = db.Insertable(new FlowNodeMessage
                {
                    BatchId = 101, SerialNumber = "second", MsgId = $"message-{sequence}", SendTime = time.AddSeconds(sequence),
                }).ExecuteReturnIdentity();
                FlowNodeMessagePayloadStorage.SaveSendPayload(db, messageId, $"payload-{sequence}");
                db.Insertable(new FlowExecutionEvent
                {
                    RunRecordId = run.Id, SequenceNo = sequence, EventKey = $"event-{sequence}",
                    EventType = "NodeExecuted", OccurredTimeUtc = time.AddSeconds(sequence),
                }).ExecuteCommand();
            }
        }
        byte[] before = File.ReadAllBytes(path);
        var source = new FlowAnalysisDataSource(path);

        var requests = await Task.WhenAll(
            Task.Run(() => source.GetRunDetails(101, "second")),
            Task.Run(() => source.GetRunDetails(100, "first")));
        var current = requests[0];
        var previous = requests[1];

        Assert.Equal("second", Assert.Single(current.Records).SerialNumber);
        Assert.Equal("second", current.Run?.SerialNumber);
        Assert.Equal(new[] { "message-1", "message-2" }, current.Messages.Select(item => item.MsgId));
        Assert.Equal(new long[] { 1, 2 }, current.Events.Select(item => item.SequenceNo));
        Assert.All(current.Messages, item => Assert.Null(item.SendPayload));
        Assert.Equal("payload-1", source.GetMessagePayloads(current.Messages[0].Id).SendPayload);
        Assert.Equal("first", Assert.Single(previous.Records).SerialNumber);
        Assert.Null(previous.Run);
        Assert.Empty(previous.Messages);
        Assert.Empty(previous.Events);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MessagePagesReloadSelectedPayloadsWithoutKeepingThemOnSessionRows(bool nodeScoped)
    {
        string path = CreateDatabase();
        const int batchId = 101;
        const string serial = "second";
        using var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
        });
        FlowNodeRecord record = db.Queryable<FlowNodeRecord>().Where(node => node.BatchId == batchId).First();
        int firstId = AddMessage("first-message", record.StartTime);
        int secondId = AddMessage("second-message", record.StartTime.AddMilliseconds(1));
        FlowNodeMessagePayloadStorage.SaveSendPayload(db, firstId, """{"sample":4}""");
        FlowNodeMessagePayloadStorage.SaveRecvPayload(db, firstId, "before selection");
        var source = new FlowAnalysisDataSource(path);

        WithWindow(path, window =>
        {
            var frame = Assert.IsType<Frame>(window.FindName("AnalysisFrame"));
            window.Show();
            PumpUntil(() => !Field<bool>(window, "_isNavigationLoading") &&
                (nodeScoped ? frame.Content is FlowNodeAnalysisPage : frame.Content is FlowExecutionOverviewPage));
            if (!nodeScoped)
            {
                var overview = Assert.IsType<FlowExecutionOverviewPage>(frame.Content);
                Assert.IsType<Button>(overview.FindName("OpenMessagesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => frame.Content is FlowMessageAnalysisPage);
            }

            var page = Assert.IsAssignableFrom<Page>(frame.Content);
            var list = Assert.IsType<ListView>(page.FindName("MessageListView"));
            var send = Assert.IsType<TextBox>(page.FindName("SendPayloadTextBox"));
            var receive = Assert.IsType<TextBox>(page.FindName(nodeScoped ? "RecvPayloadTextBox" : "ReceivePayloadTextBox"));
            var first = Assert.Single(list.Items.OfType<FlowNodeMessage>(), item => item.Id == firstId);
            var second = Assert.Single(list.Items.OfType<FlowNodeMessage>(), item => item.Id == secondId);
            string missingSend = nodeScoped ? string.Empty : EngineLocalization.Get("（无发送 Payload）");
            string missingReceive = nodeScoped ? string.Empty : EngineLocalization.Get("（尚未收到 Payload）");

            list.SelectedItem = first;
            PumpUntil(() => receive.Text == "before selection");
            Assert.Contains("\"sample\": 4", send.Text, StringComparison.Ordinal);
            SelectMessageWithoutPayloads();

            FlowNodeMessagePayloadStorage.SaveRecvPayload(db, firstId, "after selection");
            list.SelectedItem = first;
            PumpUntil(() => receive.Text == "after selection");
            Assert.Contains("\"sample\": 4", send.Text, StringComparison.Ordinal);
            SelectMessageWithoutPayloads();

            db.Ado.ExecuteCommand("UPDATE FlowNodeMessage SET recv_payload_gzip = X'01020304' WHERE id = @id",
                new SugarParameter("@id", firstId));
            string error = Assert.Throws<InvalidDataException>(() => source.GetMessagePayloads(firstId)).Message;
            list.SelectedItem = first;
            PumpUntil(() => receive.Text.Contains(error, StringComparison.Ordinal));
            Assert.Equal(send.Text, receive.Text);
            Assert.All(Field<FlowExecutionAnalysisSession>(window, "_session").Messages, message =>
            {
                Assert.Null(message.SendPayload);
                Assert.Null(message.RecvPayload);
            });

            void SelectMessageWithoutPayloads()
            {
                list.SelectedItem = second;
                PumpUntil(() => send.Text == missingSend && receive.Text == missingReceive);
            }
        }, () => new FlowExecutionAnalysisWindow(batchId, serial, nodeScoped ? record.NodeId : null, source));

        int AddMessage(string msgId, DateTime time) => db.Insertable(new FlowNodeMessage
        {
            BatchId = batchId, SerialNumber = serial, NodeId = record.NodeId, NodeRecordId = record.Id,
            MsgId = msgId, SendTime = time,
        }).ExecuteReturnIdentity();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunDetailsStayCoherentWhenCleanupCommitsDuringLoad(bool offline)
    {
        string path = CreateDatabase();
        const int batchId = 101;
        const string serial = "second";
        string connectionString = $"Data Source={path};Pooling=False";
        using var writer = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = connectionString, DbType = DbType.Sqlite, IsAutoCloseConnection = true,
        });
        writer.Ado.ExecuteCommand("PRAGMA journal_mode=WAL");
        int runId = writer.Queryable<FlowRunRecord>().Where(run => run.BatchId == batchId).First().Id;
        FlowNodeRecord record = writer.Queryable<FlowNodeRecord>().Where(node => node.BatchId == batchId).First();
        int messageId = writer.Insertable(new FlowNodeMessage
        {
            BatchId = batchId, SerialNumber = serial, NodeRecordId = record.Id, SendTime = record.StartTime,
        }).ExecuteReturnIdentity();
        long eventId = writer.Insertable(new FlowExecutionEvent
        {
            RunRecordId = runId, SequenceNo = 1, EventKey = "before-cleanup", OccurredTimeUtc = record.StartTime.ToUniversalTime(),
        }).ExecuteReturnBigIdentity();

        var source = new FlowAnalysisDataSource(offline ? path : null);
        using var reader = offline ? new ReadOnlySqliteDatabase(path).OpenClient() : new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = connectionString, DbType = DbType.Sqlite, IsAutoCloseConnection = true,
        });
        bool cleanupCommitted = false;
        reader.Aop.OnLogExecuting = (sql, _) =>
        {
            if (cleanupCommitted || !sql.Contains("FlowNodeRecord", StringComparison.OrdinalIgnoreCase))
                return;

            using var cleanup = new SqliteConnection(connectionString);
            cleanup.Open();
            using var transaction = cleanup.BeginTransaction();
            using var command = cleanup.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM FlowExecutionEvent WHERE run_record_id = $runId;
                DELETE FROM FlowNodeMessage WHERE batch_id = $batchId;
                DELETE FROM FlowNodeRecord WHERE batch_id = $batchId;
                DELETE FROM FlowRunRecord WHERE id = $runId;
                """;
            command.Parameters.AddWithValue("$runId", runId);
            command.Parameters.AddWithValue("$batchId", batchId);
            command.ExecuteNonQuery();
            transaction.Commit();
            cleanupCommitted = true;
        };

        var details = source.GetRunDetails(batchId, serial, runId, readClient: reader);

        Assert.True(cleanupCommitted);
        Assert.Equal(runId, details.Run?.Id);
        Assert.Equal(record.Id, Assert.Single(details.Records).Id);
        Assert.Equal(messageId, Assert.Single(details.Messages).Id);
        Assert.Equal(eventId, Assert.Single(details.Events).Id);
        Assert.Null(reader.Ado.Transaction);

        var refreshed = source.GetRunDetails(batchId, serial, runId, readClient: reader);
        Assert.Null(refreshed.Run);
        Assert.Empty(refreshed.Records);
    }

    [Theory]
    [InlineData(false, "invalid JSON")]
    [InlineData(true, "invalid JSON")]
    [InlineData(false, """{"elapsedMs":null}""")]
    [InlineData(true, """{"elapsedMs":"2"}""")]
    public void SessionKeepsChronologicalEventSnapshotAndStablePhaseTies(bool disordered, string postProcessData)
    {
        DateTime start = new(2026, 10, 3, 8, 0, 0, DateTimeKind.Utc);
        FlowExecutionEvent[] chronological =
        [
            MakeEvent(1, 1, 0, "PreProcessStarted"),
            MakeEvent(2, 2, 100, "PreProcessCompleted", """{"elapsedMs":90}"""),
            MakeEvent(3, 3, 100, "PreProcessCompleted", """{"elapsedMs":17}"""),
            MakeEvent(4, 3, 100, "PreProcessCompleted", """{"elapsedMs":29}"""),
            MakeEvent(5, 5, 200, "PostProcessStarted"),
            MakeEvent(6, 6, 340, "PostProcessCompleted", postProcessData),
            MakeEvent(7, 7, 500, "PostProcessStarted"),
        ];
        List<FlowExecutionEvent> events = disordered
            ? [chronological[5], chronological[0], chronological[2], chronological[6], chronological[4], chronological[1], chronological[3]]
            : [.. chronological];

        var session = new FlowExecutionAnalysisSession(1, "SN", null, null, [], [], events, start, 0);
        events.Clear();

        Assert.Equal(chronological, session.Events);
        Assert.Equal(new FlowExecutionPhaseSummary(29, 140), session.PhaseSummary);

        FlowExecutionEvent MakeEvent(long id, long sequence, int offsetMs, string type, string? data = null) => new()
        {
            Id = id,
            SequenceNo = sequence,
            OccurredTimeUtc = start.AddMilliseconds(offsetMs),
            EventType = type,
            DataJson = data,
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionMergesOnlyValidActivityAndKeepsMessageOwnership(bool disordered)
    {
        DateTime start = new(2026, 10, 3, 8, 0, 0);
        var first = Node(1, 0, 200, 180);
        var second = Node(2, 0, 300, 180);
        var invalid = Node(3, 400, 399, 70);
        var open = Node(4, 500, null, 0);
        var timedOut = Node(5, 600, 650, 20);
        var shortRun = Node(6, 800, 801.9, 0);
        var last = Node(7, 950, 999.9, 30);
        List<FlowNodeRecord> nodes = [first, second, invalid, open, timedOut, shortRun, last];
        var exact = Message(1, first, first.Id, "sn", FlowMessageState.Success);
        var ignored = Message(2, first, null, "sn", FlowMessageState.Timeout);
        var wrongSerial = Message(3, timedOut, timedOut.Id, "unrelated", FlowMessageState.Success);
        var legacy = Message(4, timedOut, null, "sn", FlowMessageState.Success);
        legacy.StatusCode = -2;
        List<FlowNodeMessage> messages = [exact, ignored, wrongSerial, legacy];
        if (disordered)
        {
            nodes.Reverse();
            messages.Reverse();
        }

        var session = new FlowExecutionAnalysisSession(1, "sn", null, null, nodes, messages, [], start, 100);
        nodes.Clear();
        messages.Clear();

        Assert.Equal(new[] { first, second, invalid, open, timedOut, shortRun, last }, session.Records);
        Assert.Equal(new[] { exact, ignored, wrongSerial, legacy }, session.Messages);
        Assert.Equal(new[] { first, second, invalid, last, open, timedOut, shortRun }, session.DurationItems.Select(item => item.Record));
        Assert.Same(exact, Assert.Single(session.GetMessages(first)));
        Assert.Same(legacy, Assert.Single(session.GetMessages(timedOut)));
        Assert.Equal(new FlowExecutionAnalysisSummary(999, 350, 649, 110, 460, 7, 2, 2, first.NodeName, 180), session.Summary);
        Assert.Equal(new[] { false, false, false, true, true, false, false }, session.EnumerateExportRecords().Select(row => row.IsTimedOut));

        FlowNodeRecord Node(int id, int startMs, double? endMs, long elapsed) => new()
        {
            Id = id, BatchId = 1, SerialNumber = "sn", NodeId = $"node-{id}", NodeName = $"Node {id}",
            StartTime = start.AddMilliseconds(startMs), EndTime = endMs.HasValue ? start.AddMilliseconds(endMs.Value) : null,
            ElapsedMs = elapsed,
        };

        static FlowNodeMessage Message(int id, FlowNodeRecord node, int? nodeId, string serial, FlowMessageState state) => new()
        {
            Id = id, BatchId = node.BatchId, SerialNumber = serial, NodeRecordId = nodeId, NodeId = node.NodeId,
            SendTime = node.StartTime, State = state,
        };
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ExportRecordsKeepFirstDurationMatchForDuplicateIdentities(int repeatedId)
    {
        DateTime start = new(2026, 10, 3, 8, 0, 0);
        var completed = new FlowNodeRecord { Id = repeatedId, BatchId = 1, SerialNumber = "sn", NodeId = "a", StartTime = start, EndTime = start.AddSeconds(1), ElapsedMs = 1000 };
        var open = new FlowNodeRecord { Id = repeatedId, BatchId = 1, SerialNumber = "sn", NodeId = "a", StartTime = start };
        var other = new FlowNodeRecord { Id = 2, BatchId = 1, SerialNumber = "sn", NodeId = "b", StartTime = start.AddSeconds(1) };
        var session = new FlowExecutionAnalysisSession(1, "sn", null, null, [open, completed, other], [], [], start.AddSeconds(2), 0);

        Assert.Equal(new[] { (open, false), (completed, false), (other, true) }, session.EnumerateExportRecords());
    }

    [Theory]
    [InlineData(201, "same-product")]
    [InlineData(0, "same-product")]
    [InlineData(0, "\t\u3000")]
    public void TemplateAnalysisCanNavigateDistinctJournalRunsWithTheSameBatchAndSerial(int batchId, string serial)
    {
        string path = CreateDatabase();
        int? businessBatch = batchId == 0 ? null : batchId;
        DateTime start = new(2026, 10, 4, 8, 0, 0, DateTimeKind.Utc);
        int firstId, middleId, lastId;

        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        using (var journal = new FlowExecutionJournal(db))
        {
            var snapshot = FlowTemplateSnapshotFactory.Create(1, [83, 84, 78, 68, 1], flowKey: "flow");
            firstId = RecordRun("first-attempt", 0, "Earlier startup failure.");
            middleId = RecordRun("second-attempt", 1, null);
            lastId = RecordRun("third-attempt", 2, "Latest startup failure.");

            int foreignId = db.Insertable(new FlowRunRecord
            {
                BatchId = businessBatch, SerialNumber = serial, TemplateId = 2, FlowKey = "another-flow", RunKey = "foreign-run",
                Status = FlowStatus.Completed, StartedTimeUtc = start.AddMinutes(3), CompletedTime = start.AddMinutes(4).ToLocalTime(),
            }).ExecuteReturnIdentity();
            int foreignNodeId = db.Insertable(new FlowNodeRecord
            {
                BatchId = batchId, SerialNumber = serial, NodeId = "foreign-node", StartTime = start.AddMinutes(3),
            }).ExecuteReturnIdentity();
            db.Insertable(new FlowNodeAttempt
            {
                RunRecordId = foreignId, LegacyNodeRecordId = foreignNodeId, NodeId = "foreign-node",
                InvocationId = "foreign-attempt", AttemptNo = 1, StartedTimeUtc = start.AddMinutes(3),
            }).ExecuteCommand();
            db.Insertable(new FlowRunRecord
            {
                SerialNumber = serial, TemplateId = 1, FlowKey = "flow", Status = FlowStatus.Completed,
                CompletedTime = start.AddMinutes(5).ToLocalTime(),
            }).ExecuteCommand();

            int RecordRun(string runKey, int minute, string? reason)
            {
                DateTime begin = start.AddMinutes(minute);
                FlowRunRecord run = journal.BeginRun(snapshot, new FlowRunRecord
                {
                    RunKey = runKey, BatchId = businessBatch, SerialNumber = serial, TemplateId = 1, FlowKey = "flow", StartedTimeUtc = begin,
                });
                if (reason != null)
                    journal.AppendEvent(new FlowExecutionEvent
                    {
                        RunRecordId = run.Id, EventKey = "run-ended", EventType = "RunEndedBeforeFinalization", Message = reason,
                        OccurredTimeUtc = begin.AddSeconds(1),
                    });
                journal.CompleteRun(run.Id, reason == null ? FlowStatus.Completed : FlowStatus.Failed, 1000,
                    begin.AddSeconds(1), reason == null ? FlowFinalOutcome.Succeeded : FlowFinalOutcome.Failed);
                return run.Id;
            }
        }

        WithWindow(path, window =>
        {
            var previous = Assert.IsType<Button>(window.FindName("PreviousSameFlowRunButton"));
            var next = Assert.IsType<Button>(window.FindName("NextSameFlowRunButton"));
            window.Show();
            AssertRun(lastId, "Latest startup failure.");
            var order = Field<IReadOnlyList<FlowRunNavigationItem>>(window, "_sameFlowRuns");
            Assert.Equal(new int?[] { firstId, middleId, lastId }, order.Where(item => item.BatchId == batchId).Select(item => item.RunRecordId));

            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertRun(middleId, null);
            Assert.IsType<Button>(window.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertRun(middleId, null);
            Assert.True(previous.IsEnabled);
            Assert.True(next.IsEnabled);
            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertRun(firstId, "Earlier startup failure.");
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertRun(middleId, null);
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertRun(lastId, "Latest startup failure.");

            void AssertRun(int id, string? reason)
            {
                PumpUntil(() => Field<FlowExecutionAnalysisSession?>(window, "_session")?.Run?.Id == id
                    && !Field<bool>(window, "_isNavigationLoading"));
                var session = Field<FlowExecutionAnalysisSession>(window, "_session");
                Assert.Empty(session.Records);
                if (reason == null)
                    Assert.Empty(session.Events);
                else
                    Assert.Equal(reason, Assert.Single(session.Events).Message);
            }
        }, () => new FlowExecutionAnalysisWindow(new FlowIdentity(1, "flow", "Test flow"), _ => false, new FlowAnalysisDataSource(path, "Offline journal")));
    }

    [Theory]
    [InlineData(202)]
    [InlineData(0)]
    public void AllFlowNavigationCanOpenAndTraverseJournalOnlyRunsAcrossTemplates(int batch)
    {
        string path = CreateDatabase();
        const string serial = "reused-product";
        DateTime start = new(2026, 10, 4, 8, 0, 0, DateTimeKind.Local);
        int firstRunId, middleRunId, lastRunId, middleNodeId;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            firstRunId = AddRun("flow-a", start, FlowStatus.Canceled);
            middleRunId = AddRun("flow-b", start.AddMinutes(1), FlowStatus.Completed);
            lastRunId = AddRun("flow-a", start.AddMinutes(2), FlowStatus.Failed);
            middleNodeId = db.Insertable(new FlowNodeRecord
            {
                BatchId = batch, SerialNumber = serial, NodeId = "camera", StartTime = start.AddMinutes(1),
                EndTime = start.AddMinutes(1).AddSeconds(1),
            }).ExecuteReturnIdentity();
            db.Insertable(new FlowNodeAttempt
            {
                RunRecordId = middleRunId, LegacyNodeRecordId = middleNodeId, NodeId = "camera", InvocationId = "camera-attempt",
                AttemptNo = 1, StartedTimeUtc = start.AddMinutes(1).ToUniversalTime(),
            }).ExecuteCommand();

            int AddRun(string flowKey, DateTime time, FlowStatus status) => db.Insertable(new FlowRunRecord
            {
                BatchId = batch == 0 ? null : batch, SerialNumber = serial, FlowKey = flowKey, RunKey = $"{flowKey}-{status}",
                StartedTimeUtc = time.ToUniversalTime(), CompletedTime = time.AddSeconds(1), Status = status,
            }).ExecuteReturnIdentity();
        }

        byte[] before = File.ReadAllBytes(path);
        WithWindow(path, window =>
        {
            var previous = Assert.IsType<Button>(window.FindName("PreviousRunButton"));
            var next = Assert.IsType<Button>(window.FindName("NextRunButton"));
            window.Show();
            Assert.Empty(WaitForRun(lastRunId).Records);
            Assert.False(next.IsEnabled);
            Assert.True(previous.IsEnabled);
            Assert.Contains($"Run #{middleRunId}", Assert.IsType<string>(previous.ToolTip));

            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(middleNodeId, Assert.Single(WaitForRun(middleRunId).Records).Id);
            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(WaitForRun(firstRunId).Records);

            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(middleNodeId, Assert.Single(WaitForRun(middleRunId).Records).Id);
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(WaitForRun(lastRunId).Records);

            FlowExecutionAnalysisSession WaitForRun(int id)
            {
                PumpUntil(() => Field<FlowExecutionAnalysisSession?>(window, "_session")?.Run?.Id == id
                    && !Field<bool>(window, "_isNavigationLoading"));
                return Field<FlowExecutionAnalysisSession>(window, "_session");
            }
        }, () => new FlowExecutionAnalysisWindow(_ => false, new FlowAnalysisDataSource(path, "Offline journal")));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(206)]
    [InlineData(0)]
    public void NodeHistoryOpensTheRecordedOwnerWhenTheBatchAndSerialAreReused(int batch)
    {
        string path = CreateDatabase();
        const string nodeId = "history-camera";
        const string serial = "same-serial";
        DateTime start = new(2026, 10, 4, 8, 0, 0, DateTimeKind.Local);
        int earlierRunId, laterRunId, earlierNodeId, laterNodeId, unlinkedNodeId;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            earlierRunId = AddRun("earlier", start, FlowStatus.Failed);
            laterRunId = AddRun("later", start.AddMinutes(1), FlowStatus.Completed);
            earlierNodeId = AddNode(start, earlierRunId);
            laterNodeId = AddNode(start.AddMinutes(1), laterRunId);
            unlinkedNodeId = AddNode(start.AddMinutes(-1), null);

            int AddRun(string key, DateTime time, FlowStatus status) => db.Insertable(new FlowRunRecord
            {
                BatchId = batch == 0 ? null : batch, SerialNumber = serial, FlowKey = "history-flow", RunKey = key,
                StartedTimeUtc = time.ToUniversalTime(), CompletedTime = time.AddSeconds(1), Status = status,
            }).ExecuteReturnIdentity();

            int AddNode(DateTime time, int? runId)
            {
                int id = db.Insertable(new FlowNodeRecord
                {
                    BatchId = batch, SerialNumber = serial, NodeId = nodeId, NodeName = "Camera", StartTime = time, EndTime = time.AddSeconds(1),
                }).ExecuteReturnIdentity();
                if (runId.HasValue)
                    db.Insertable(new FlowNodeAttempt
                    {
                        RunRecordId = runId.Value, LegacyNodeRecordId = id, NodeId = nodeId, InvocationId = $"node-{id}",
                        AttemptNo = 1, StartedTimeUtc = time.ToUniversalTime(),
                    }).ExecuteCommand();
                db.Insertable(new FlowNodeMessage
                {
                    BatchId = batch, SerialNumber = serial, NodeId = nodeId, NodeRecordId = id, SendTime = time,
                }).ExecuteCommand();
                return id;
            }
        }

        byte[] before = File.ReadAllBytes(path);
        WithWindow(path, window =>
        {
            var frame = Assert.IsType<Frame>(window.FindName("AnalysisFrame"));
            window.Show();
            AssertSelected(laterRunId, laterNodeId, FlowStatus.Completed);
            SelectHistoryNode(earlierNodeId);
            AssertSelected(earlierRunId, earlierNodeId, FlowStatus.Failed);
            Assert.IsType<Button>(window.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AssertSelected(earlierRunId, earlierNodeId, FlowStatus.Failed);
            SelectHistoryNode(unlinkedNodeId);
            AssertSelected(null, unlinkedNodeId, null);

            void SelectHistoryNode(int id)
            {
                var page = Assert.IsType<FlowNodeAnalysisPage>(frame.Content);
                var history = Assert.IsType<ListView>(page.FindName("NodeHistoryListView"));
                PumpUntil(() => history.Items.Count == 3);
                history.SelectedItem = Assert.Single(history.Items.OfType<FlowNodeHistoryAnalysis>(), item => item.Record.Id == id);
            }

            void AssertSelected(int? runId, int id, FlowStatus? status)
            {
                PumpUntil(() => Field<FlowAnalysisNavigationState?>(window, "_currentState")?.RecordId == id
                    && !Field<bool>(window, "_isNavigationLoading"));
                var session = Field<FlowExecutionAnalysisSession>(window, "_session");
                Assert.Equal(runId, session.Run?.Id);
                Assert.Equal(status, session.Run?.Status);
                Assert.Equal(id, Assert.Single(session.Records).Id);
                Assert.Equal(id, Assert.Single(session.Messages).NodeRecordId);
            }
        }, () => new FlowExecutionAnalysisWindow(nodeId, "Camera", null, new FlowAnalysisDataSource(path, "Offline journal")));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void SameFlowNavigationKeepsDistinctBatchesThatReuseTheSameSerial()
    {
        DateTime first = new(2026, 10, 3, 8, 0, 0);
        DateTime second = first.AddMinutes(1);
        var sameFlowRuns = new[]
        {
            new FlowRunRecord { BatchId = 101, SerialNumber = "reused", CompletedTime = first },
            new FlowRunRecord { BatchId = 102, SerialNumber = "reused", CompletedTime = second },
        };
        var nodeRuns = new FlowRunNavigationSummary[]
        {
            new(101, "reused", first.AddSeconds(-1), 1),
            new(102, "reused", second.AddSeconds(-1), 2),
            new(103, "reused", second.AddMinutes(1), 3),
        };

        var navigation = FlowExecutionAnalysisWindow.BuildSameFlowRunOrder(sameFlowRuns, nodeRuns);

        Assert.Equal(new[] { new FlowRunNavigationItem(101, "reused", first), new FlowRunNavigationItem(102, "reused", second) }, navigation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SupersededOrClosedPageCannotBeRepopulatedByDeferredWork(bool close)
    {
        string path = CreateDatabase();
        WithWindow(path, window =>
        {
            FlowExecutionOverviewPage? oldPage = null;
            Task? replacement = null;
            var frame = (Frame)window.FindName("AnalysisFrame");
            frame.Navigated += (_, e) =>
            {
                if (e.Content is FlowExecutionOverviewPage page)
                    page.Loaded += (_, _) =>
                    {
                        if (oldPage != null) return;
                        oldPage = page;
                        if (close) window.Close();
                        else replacement = (Task)typeof(FlowExecutionAnalysisWindow).GetMethod("LoadRunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(window, [100, "first", null, false, null, null])!;
                    };
            };
            window.Show();
            PumpUntil(() => oldPage != null && (close || replacement!.IsCompleted && !Field<bool>(window, "_isNavigationLoading")));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Null(((ContentControl)oldPage!.FindName("TimelineHost")).Content);
            if (close)
            {
                Assert.Null(frame.Content);
                Assert.Empty(Field<IReadOnlyList<FlowRunNavigationItem>>(window, "_allRuns"));
            }
            else
            {
                replacement!.GetAwaiter().GetResult();
                Assert.Equal("first", Field<FlowExecutionAnalysisSession>(window, "_session").SerialNumber);
                Assert.False(((Button)window.FindName("PreviousSameFlowRunButton")).IsEnabled);
                Assert.True(((Button)window.FindName("NextSameFlowRunButton")).IsEnabled);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalLookupKeepsReusedBatchSerialsSeparate(bool offline)
    {
        string path = ConfigService.Instance.GetRequiredService<FlowNodeRecordConfig>().SqliteDbPath;
        string tempDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        Assert.StartsWith(tempDirectory, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        using var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite, IsAutoCloseConnection = true });
        FlowDiagnosticsMaintenanceGate.RunExclusive(() => FlowDiagnosticsSchemaMigrator.EnsureSchema(db));
        const int batchId = int.MaxValue - 763;
        string prefix = Guid.NewGuid().ToString("N");
        DateTime started = new(2026, 10, 3, 8, 0, 0);
        var inserted = new List<int>();
        try
        {
            InsertRun("same", started);
            int matching = InsertRun("same", started);
            int blank = InsertRun("\t\u3000", started.AddMinutes(1));
            InsertRun("other", started.AddMinutes(2));
            var source = new FlowAnalysisDataSource(offline ? path : null);

            Assert.Null(source.GetFlowRun(batchId, "missing"));
            Assert.Null(source.GetFlowRun(batchId, "SAME"));
            Assert.Equal(blank, source.GetFlowRun(batchId, null)?.Id);
            Assert.Equal(blank, source.GetFlowRun(batchId, "")?.Id);
            Assert.Equal(matching, source.GetFlowRun(batchId, "same")?.Id);
        }
        finally
        {
            db.Deleteable<FlowRunRecord>().Where(run => inserted.Contains(run.Id)).ExecuteCommand();
        }

        int InsertRun(string serial, DateTime timestamp)
        {
            int id = db.Insertable(new FlowRunRecord
            {
                BatchId = batchId,
                SerialNumber = serial,
                TemplateId = 1,
                RunKey = prefix + inserted.Count,
                StartedTimeUtc = timestamp,
                CompletedTime = timestamp.AddSeconds(1),
            }).ExecuteReturnIdentity();
            inserted.Add(id);
            return id;
        }
    }

    [Fact]
    public void NavigationSummariesPreserveLegacyTimesAndBatchSerialOrdering()
    {
        string path = Path.Combine(_directory, "navigation.db");
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite, IsAutoCloseConnection = false }))
        {
            db.Ado.ExecuteCommand("""
                CREATE TABLE FlowNodeRecord (id INTEGER PRIMARY KEY, batch_id INTEGER, serial_number TEXT,
                    node_id TEXT, start_time TEXT, elapsed_ms INTEGER);
                INSERT INTO FlowNodeRecord VALUES
                    (1, 100, 'sn', 'node', '2026-10-03 08:00:00', 0),
                    (2, 101, 'sn', 'node', '2026-10-03 08:00:00.0000002', 0),
                    (3, 101, 'sn', 'node', '2026-10-03 08:00:00.0000001', 0),
                    (4, 101, 'SN', 'node', '2026-10-03 08:00:00.0000001', 0),
                    (5, 101, NULL, 'node', '2026-10-03 08:01:00', 0),
                    (6, 101, '　', 'node', '2026-10-03 08:00:00', 0),
                    (7, 102, 'sn', 'node', '2026-10-03 09:00:00', 0),
                    (8, 102, 'sn', 'node', '2026-10-03T09:01:00+14:00', 0),
                    (9, 102, 'quoted''sn', 'node', '2026-10-03 09:02:00', 0);
                """);
        }

        byte[] before = File.ReadAllBytes(path);
        var source = new FlowAnalysisDataSource(path);
        var recent = FlowExecutionAnalysisWindow.BuildFlowRunOrder(source.GetRecentRunSummaries(2, default));
        var rows = source.GetByRun(101, null).Concat(source.GetByRun(102, null)).ToArray();
        var expected = rows.GroupBy(row => (row.BatchId, Serial: string.IsNullOrWhiteSpace(row.SerialNumber) ? "" : row.SerialNumber))
            .OrderBy(run => run.Min(row => row.StartTime)).ThenBy(run => run.Min(row => row.Id))
            .Select(run => new FlowRunNavigationItem(run.Key.BatchId, run.Key.Serial, run.Min(row => row.StartTime)));

        Assert.Equal(expected, recent);
        var bySerial = source.GetRunSummariesForFlowRuns(
            [
                new FlowRunRecord { SerialNumber = "sn" },
                new FlowRunRecord { SerialNumber = "sn" },
                new FlowRunRecord { SerialNumber = "quoted'sn" },
                new FlowRunRecord { SerialNumber = "　" },
            ], default);
        Assert.Equal(new[] { "quoted'sn", "sn" }, bySerial.Select(row => row.SerialNumber).Distinct().Order(StringComparer.Ordinal));
        var sameFlow = FlowExecutionAnalysisWindow.BuildSameFlowRunOrder(
            [new FlowRunRecord { SerialNumber = "sn", CompletedTime = new DateTime(2026, 10, 4) }], bySerial);
        var latest = expected.Where(run => run.SerialNumber == "sn").OrderByDescending(run => run.ExecutedTime).First();
        Assert.Equal(latest.BatchId, Assert.Single(sameFlow).BatchId);

        FlowRunRecord[] batched =
        [
            new FlowRunRecord { BatchId = 101, SerialNumber = "sn", CompletedTime = new DateTime(2026, 10, 4) },
            new FlowRunRecord { SerialNumber = "　" },
        ];
        var restricted = source.GetRunSummariesForFlowRuns(batched, default);
        Assert.Equal(101, Assert.Single(restricted).BatchId);
        Assert.Equal(FlowExecutionAnalysisWindow.BuildSameFlowRunOrder(batched, bySerial),
            FlowExecutionAnalysisWindow.BuildSameFlowRunOrder(batched, restricted));

        var mixed = batched.Append(new FlowRunRecord { SerialNumber = "sn", CompletedTime = new DateTime(2026, 10, 5) }).ToArray();
        var unrestricted = source.GetRunSummariesForFlowRuns(mixed, default);
        Assert.Contains(unrestricted, row => row.BatchId == 102 && row.SerialNumber == "sn");
        Assert.Equal(FlowExecutionAnalysisWindow.BuildSameFlowRunOrder(mixed, bySerial),
            FlowExecutionAnalysisWindow.BuildSameFlowRunOrder(mixed, unrestricted));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    private string CreateDatabase()
    {
        string path = Path.Combine(_directory, "analysis.db");
        using var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite, IsAutoCloseConnection = false });
        FlowDiagnosticsSchemaMigrator.EnsureSchema(db);
        DateTime time = new(2026, 10, 3, 8, 0, 0);
        for (int i = 0; i < 2; i++)
        {
            string serial = i == 0 ? "first" : "second";
            DateTime start = time.AddMinutes(i);
            db.Insertable(new FlowRunRecord { BatchId = i == 0 ? null : 101, SerialNumber = serial, TemplateId = 1, FlowKey = "flow", FlowName = "Test flow", RunKey = serial, StartedTimeUtc = i == 0 ? null : start.ToUniversalTime(), CompletedTime = start.AddSeconds(1) }).ExecuteCommand();
            db.Insertable(new FlowNodeRecord { BatchId = 100 + i, SerialNumber = serial, NodeId = "node", NodeName = "Camera", NodeType = "Camera", StartTime = start, EndTime = start.AddSeconds(1), ElapsedMs = 1000 }).ExecuteCommand();
        }
        return path;
    }

    private static void WithWindow(string path, Action<FlowExecutionAnalysisWindow> action,
        Func<FlowExecutionAnalysisWindow>? createWindow = null) => WpfTestHost.Invoke(() =>
    {
        var resources = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToList();
        foreach (var resource in resources) Application.Current.Resources.MergedDictionaries.Add(resource);
        var window = createWindow?.Invoke() ?? new FlowExecutionAnalysisWindow(path, "Read-only test", 101, "second");
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Left = -20000;
        try { action(window); }
        finally
        {
            window.Close();
            foreach (var resource in resources) Application.Current.Resources.MergedDictionaries.Remove(resource);
        }
    });

    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static void PumpUntil(Func<bool> complete)
    {
        var frame = new DispatcherFrame();
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.ApplicationIdle,
            (_, _) => { if (complete() || DateTime.UtcNow >= deadline) frame.Continue = false; }, Dispatcher.CurrentDispatcher);
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(complete(), "Analysis loading did not complete.");
    }

    public void Dispose()
    {
        string path = Path.GetFullPath(_directory);
        if (!path.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected test directory.");
        Directory.Delete(path, recursive: true);
    }
}
