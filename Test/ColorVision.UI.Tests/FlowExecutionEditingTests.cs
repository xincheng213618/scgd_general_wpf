using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Integration;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.FlowProcessing.PreProcess;
using ColorVision.Engine.FlowProcessing.Scheduling;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.Scheduler;
using ColorVision.Scheduler.Data;
using ColorVision.UI;
using ColorVision.UI.Views;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Runtime;
using FlowEngineLib.Start;
using Quartz;
using SqlSugar;
using ST.Library.UI.NodeEditor;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class FlowExecutionEditingTests
{
    private static readonly FieldInfo ConfigHandlerInstance = typeof(ConfigHandler).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditorExplainsTheSelectedStartsRemoteDependencyWhenRegistryIsUnavailable(bool connected)
    {
        WithFixture(fixture =>
        {
            var remote = new FlowTestServerNode { Token = "test-private-token" };
            remote.Create();
            fixture.View.STNodeEditorMain.Nodes.Add(remote);
            Assert.Equal(ConnectionStatus.Connected, fixture.Start.Output.ConnectOption(remote.GetAllInputOptions()[0]));
            using var registry = new MqttRCService(MQTTControl.GetInstance(), _ => Task.CompletedTask, startKeepAlive: false);
            typeof(MqttRCService).GetField("_isConnect", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(registry, connected ? 1 : 0);
            var singleton = typeof(MqttRCService).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previous = singleton.GetValue(null);
            singleton.SetValue(null, registry);
            try
            {
                var failure = Assert.Throws<FlowStartRejectedException>(() => PumpUntil(fixture.Session.RunFlowAsync()));
                Assert.Contains(connected ? ColorVision.Engine.Properties.Resources.TokenEmpty_RefreshingToken_PleaseRetry
                    : ColorVision.Engine.Properties.Resources.RegistryCenterNotConnected, failure.Message);
                Assert.Contains("Editing test start → Observed server (Service=TEST/Observed, DeviceCode=DEV)", failure.Message);
                Assert.DoesNotContain("test-private-token", failure.Message);
                Assert.Equal(failure.Message, fixture.View.logTextBox.Text);
                Assert.False(fixture.PreProcess.Entered.Task.IsCompleted);
            }
            finally { singleton.SetValue(null, previous); }
        });
    }

    [Theory]
    [InlineData(FlowStatus.Completed)]
    [InlineData(FlowStatus.Canceled)]
    [InlineData(FlowStatus.Failed)]
    public void BatchOutcomeStaysWithTheDatabaseThatCreatedItAfterReconnect(FlowStatus terminalStatus)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-flow-batch-affinity-");
        try
        {
            MySqlConnectedEndpoint? connected = null;
            MySqlConnectedEndpoint CreateEndpoint(string fileName) => new(endpoint => ReferenceEquals(endpoint, connected),
                () => new SqlSugarClient(new ConnectionConfig
                {
                    ConnectionString = $"Data Source={Path.Combine(directory.FullName, fileName)};Pooling=False",
                    DbType = DbType.Sqlite, InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
                }));
            MySqlConnectedEndpoint first = CreateEndpoint("a.db");
            MySqlConnectedEndpoint second = CreateEndpoint("b.db");
            using (var firstDb = first.CreateDbClient()) firstDb.CodeFirst.InitTables<MeasureBatchModel>();
            int otherBatchId;
            using (var secondDb = second.CreateDbClient())
            {
                secondDb.CodeFirst.InitTables<MeasureBatchModel>();
                otherBatchId = secondDb.Insertable(new MeasureBatchModel { Name = "other run", Code = "B", Result = "unchanged" }).ExecuteReturnIdentity();
            }

            connected = first;
            WithFixture(fixture =>
            {
                TimeSpan deadline = TimeSpan.FromSeconds(10);
                Task<FlowRunFinalizedData?> run = fixture.Session.RunFlowAsync();
                fixture.Run = run;
                PumpUntil(Task.WhenAny(fixture.PreProcess.Entered.Task, run).WaitAsync(deadline));
                Assert.True(fixture.PreProcess.Entered.Task.IsCompleted);
                MeasureBatchModel startingBatch = ReadBatch(first, otherBatchId);
                Assert.NotEqual("B", startingBatch.Code);
                Assert.Equal(FlowStatus.Ready, startingBatch.FlowStatus);
                using (var db = first.CreateDbClient())
                {
                    startingBatch.ArchiveStatus = ArchiveStatus.Archived;
                    db.Updateable(startingBatch).UpdateColumns(batch => batch.ArchiveStatus).ExecuteCommand();
                }

                // The original flow stays active while a second database with the same batch ID becomes current.
                connected = second;
                if (terminalStatus == FlowStatus.Canceled)
                    fixture.Session.StopFlow();
                fixture.PreProcess.Release.SetResult(true);

                if (terminalStatus != FlowStatus.Canceled)
                {
                    PumpUntil(Task.WhenAny(fixture.Sink.Started.Task, run).WaitAsync(deadline));
                    Assert.True(fixture.Sink.Started.Task.IsCompletedSuccessfully);
                    CVStartCFC action = fixture.Sink.Started.Task.GetAwaiter().GetResult();
                    Assert.True(FlowMeasurementBatch.TryGetBoundEndpoint(action, out var owner));
                    Assert.Same(first, owner);
                    Assert.Equal(otherBatchId, FlowMeasurementBatch.ResolveId(action, first, _ => throw new InvalidOperationException()));
                    Assert.Null(FlowMeasurementBatch.ResolveId(action, second, _ => throw new InvalidOperationException()));

                    fixture.Start.Complete(action);
                    PumpUntil(Task.WhenAny(fixture.PostProcess.Entered.Task, run).WaitAsync(deadline));
                    Assert.True(fixture.PostProcess.Entered.Task.IsCompleted);
                    Assert.Equal(FlowStatus.Completed, ReadBatch(first, otherBatchId).FlowStatus);
                    DateTime now = DateTime.UtcNow;
                    fixture.PostProcess.Release.SetResult(terminalStatus == FlowStatus.Failed
                        ? [new PostProcessExecutionResult("Synthetic required postprocess", "Test", PostProcessFailurePolicy.Required,
                            PostProcessExecutionStatus.ReturnedFalse, "synthetic error", now, now)]
                        : []);
                }

                PumpUntil(run.WaitAsync(deadline));
                MeasureBatchModel finished = ReadBatch(first, otherBatchId);
                Assert.Equal(startingBatch.Code, finished.Code);
                Assert.Equal(ArchiveStatus.Archived, finished.ArchiveStatus);
                Assert.Equal(terminalStatus, finished.FlowStatus);
                if (terminalStatus == FlowStatus.Failed) Assert.Contains("synthetic error", finished.Result);
                MeasureBatchModel untouched = ReadBatch(second, otherBatchId);
                Assert.Equal(("B", "unchanged", FlowStatus.Ready), (untouched.Code, untouched.Result, untouched.FlowStatus));
            }, () => connected);
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }

        static MeasureBatchModel ReadBatch(MySqlConnectedEndpoint endpoint, int id)
        {
            using var db = endpoint.CreateDbClient();
            return Assert.IsType<MeasureBatchModel>(db.Queryable<MeasureBatchModel>().First(batch => batch.Id == id));
        }
    }

    [Fact]
    public void CopilotFlowSnapshotIdentityIsStableAcrossRevisionsAndDistinctForOtherHosts()
    {
        WithFixture(fixture =>
        {
            var first = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot();
            Assert.Matches("^[0-9a-f]{32}$", first.SourceInstanceId);
            Assert.Equal(first.SourceInstanceId, fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().SourceInstanceId);
            using (var other = new EditingFixture())
            {
                var otherSnapshot = other.Manager.Copilot.CaptureCopilotFlowSnapshot();
                Assert.Equal(first.Revision, otherSnapshot.Revision);
                Assert.NotEqual(first.SourceInstanceId, otherSnapshot.SourceInstanceId);
            }

            var node = new LocalPoiNode();
            node.Create();
            fixture.Manager.View.STNodeEditorMain.Nodes.Add(node);
            var changed = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot();
            Assert.NotEqual(first.Revision, changed.Revision);
            Assert.Equal(first.SourceInstanceId, changed.SourceInstanceId);
        });
    }

    [Fact]
    public void CopilotValidationUsesTheWholeRevisionAndPreservesCanvasSelectionHistoryLogAndContext()
    {
        WithFixture(fixture =>
        {
            var editor = fixture.Manager.View.STNodeEditorMain;
            for (var index = 0; index < 205; index++)
            {
                var node = new LocalPoiNode();
                node.Create();
                editor.Nodes.Add(node);
            }
            var start = new TestStartNode();
            var end = new CVEndNode();
            start.Create();
            end.Create();
            editor.Nodes.Add(start);
            editor.Nodes.Add(end);
            Assert.Equal(ConnectionStatus.Connected, start.Output.ConnectOption(end.m_in_start));
            editor.ExecuteEditTransaction("Retain existing undo history", () => start.Left += 50);
            editor.SetActiveNode(start);
            editor.MoveCanvas(31, 47, false, CanvasMoveArgs.All);
            fixture.Manager.View.logTextBox.Text = "Existing diagnostic summary";
            string revision = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision;

            var valid = fixture.ValidateCopilotWithoutEditing(revision.ToUpperInvariant());

            Assert.True(valid.RevisionMatches);
            Assert.True(valid.IsValid);
            Assert.Empty(valid.Diagnostic);
            Assert.Null(valid.InvalidNodeId);
            Assert.Equal(207, valid.NodeCount);
            Assert.Equal(1, valid.ConnectionCount);
            var instance = typeof(FlowEngineManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previous = instance.GetValue(null);
            instance.SetValue(null, fixture.Manager);
            try
            {
                var environment = new ColorVision.Copilot.Mcp.CopilotMcpToolEnvironment();
                var bound = environment.FlowGraphValidator(revision, CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal(valid, bound);
                var boundSnapshot = environment.FlowSnapshotProvider(CancellationToken.None).GetAwaiter().GetResult();
                Assert.NotNull(boundSnapshot);
                Assert.Equal(fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().SourceInstanceId, boundSnapshot.SourceInstanceId);
                Assert.Equal(revision, boundSnapshot.Revision);
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                Assert.ThrowsAny<OperationCanceledException>(() => environment.FlowSnapshotProvider(cancellation.Token).GetAwaiter().GetResult());
                instance.SetValue(null, null);
                Assert.Null(environment.FlowGraphValidator(revision, CancellationToken.None).GetAwaiter().GetResult());
                Assert.Null(environment.FlowSnapshotProvider(CancellationToken.None).GetAwaiter().GetResult());
                Assert.Null(instance.GetValue(null));
            }
            finally { instance.SetValue(null, previous); }

            start.Output.DisConnectOption(end.m_in_start);
            var stale = fixture.ValidateCopilotWithoutEditing(revision);
            Assert.False(stale.RevisionMatches);
            Assert.Null(stale.IsValid);
            Assert.Null(stale.InvalidNodeId);
            Assert.Empty(stale.Diagnostic);
            Assert.NotEqual(revision, stale.Revision);
            Assert.Equal(fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision, stale.Revision);
            var invalid = fixture.ValidateCopilotWithoutEditing(stale.Revision);
            Assert.True(invalid.RevisionMatches);
            Assert.False(invalid.IsValid);
            Assert.Equal(ColorVision.Engine.Properties.Resources.Flow_NoPathFromStartToEnd, invalid.Diagnostic);
            Assert.Equal(start.Guid, invalid.InvalidNodeId);
            foreach (string malformed in new[] { "", new string('0', 63), new string('z', 64) })
                Assert.Throws<ArgumentException>(() => fixture.Manager.Copilot.ValidateCopilotFlowGraph(malformed));
            Task.Run(() => Assert.Throws<InvalidOperationException>(() => fixture.Manager.Copilot.ValidateCopilotFlowGraph(stale.Revision))).GetAwaiter().GetResult();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopilotValidationRemainsReadOnlyDuringPreparationPostProcessingAndStopping(bool postProcessing)
    {
        WithFixture(fixture =>
        {
            var template = new TemplateModel<FlowParam>("Validation phases", new FlowParam { Id = 709, Name = "Validation phases" });
            var (start, sink) = fixture.CreateMainGraph(template);
            var run = fixture.MainSession.RunFlowAsync();
            fixture.Run = run;
            PumpUntil(Task.WhenAny(fixture.PreProcess.Entered.Task, run));
            Assert.True(fixture.PreProcess.Entered.Task.IsCompleted);
            if (postProcessing)
            {
                fixture.PreProcess.Release.SetResult(true);
                PumpUntil(Task.WhenAny(sink.Started.Task, run));
                Assert.True(sink.Started.Task.IsCompleted);
                start.Complete(sink.Started.Task.Result);
                PumpUntil(Task.WhenAny(fixture.PostProcess.Entered.Task, run));
                Assert.True(fixture.PostProcess.Entered.Task.IsCompleted);
            }
            string revision = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision;
            var active = fixture.ValidateCopilotWithoutEditing(revision);
            Assert.True(active.RevisionMatches);
            Assert.NotNull(active.IsValid);
            Assert.True(active.IsExecutionActive);
            Assert.True(active.IsEditorReadOnly);
            Assert.False(fixture.Manager.FlowEngineControl.IsRunning);
            fixture.MainSession.StopFlow();
            var stopping = fixture.ValidateCopilotWithoutEditing(revision);
            Assert.True(stopping.RevisionMatches);
            Assert.NotNull(stopping.IsValid);
            Assert.True(stopping.IsExecutionActive);
            Assert.True(stopping.IsEditorReadOnly);
            Assert.True(fixture.Manager.View.IsExecutionStopping);
            if (postProcessing) fixture.PostProcess.Release.SetResult([]);
            else fixture.PreProcess.Release.SetResult(true);
            PumpUntil(run);
            var finished = fixture.ValidateCopilotWithoutEditing(fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision);
            Assert.False(finished.IsExecutionActive);
            Assert.False(finished.IsEditorReadOnly);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RunLocksPreparationGraphAndPostProcessingThenRestoresOriginalEditing(bool originallyEditable)
    {
        WithFixture(fixture =>
        {
            fixture.View.STNodeEditorMain.EnableEdit = originallyEditable;
            AssertExecutionControls(fixture.View, active: false, stopping: false, indeterminate: true);
            Task<FlowRunFinalizedData?> run = fixture.Session.RunFlowAsync();
            fixture.Run = run;

            // Editing must be locked before control returns to the caller, even before the engine starts.
            Assert.True(fixture.View.IsExecutionActive);
            fixture.AssertEditingBlocked();
            AssertExecutionControls(fixture.View, active: true, stopping: false, indeterminate: true, DispatcherPriority.Render);
            PumpUntil(Task.WhenAny(fixture.PreProcess.Entered.Task, run));
            Assert.True(fixture.PreProcess.Entered.Task.IsCompleted);
            fixture.AssertEditingBlocked();
            AssertExecutionControls(fixture.View, active: true, stopping: false, indeterminate: true);

            fixture.PreProcess.Release.SetResult(true);
            PumpUntil(Task.WhenAny(fixture.Sink.Started.Task, run));
            Assert.True(fixture.Sink.Started.Task.IsCompleted);
            Assert.True(fixture.View.FlowEngineControl.IsRunning);
            fixture.AssertEditingBlocked();
            AssertExecutionControls(fixture.View, active: true, stopping: false, indeterminate: true);

            fixture.Start.Complete(fixture.Sink.Started.Task.Result);
            PumpUntil(Task.WhenAny(fixture.PostProcess.Entered.Task, run));
            Assert.True(fixture.PostProcess.Entered.Task.IsCompleted);
            Assert.False(fixture.View.FlowEngineControl.IsRunning);
            fixture.AssertEditingBlocked();
            AssertExecutionControls(fixture.View, active: true, stopping: false, indeterminate: true);
            string pendingSummary = fixture.View.logTextBox.Text;
            Assert.Contains(EngineLocalization.Get("正在收尾…"), pendingSummary);

            fixture.View.StopFlowCommand.Execute(null);
            Assert.False(run.IsCompleted);
            fixture.AssertEditingBlocked();
            AssertExecutionControls(fixture.View, active: true, stopping: true, indeterminate: true, DispatcherPriority.Render);
            Assert.Equal(pendingSummary, fixture.View.logTextBox.Text);
            fixture.View.StopFlowCommand.Execute(null);
            Assert.Equal(pendingSummary, fixture.View.logTextBox.Text);
            fixture.PostProcess.Release.SetResult([]);
            PumpUntil(run);

            Assert.Equal(FlowFinalOutcome.Succeeded, run.Result!.FinalOutcome);
            Assert.False(fixture.View.IsExecutionActive);
            Assert.Equal(originallyEditable, fixture.View.STNodeEditorMain.EnableEdit);
            Assert.Equal(originallyEditable, fixture.View.ClearCommand.CanExecute(null));
            AssertExecutionControls(fixture.View, active: false, stopping: false, indeterminate: true);
            string completedSummary = fixture.View.logTextBox.Text;
            Assert.Contains(EngineLocalization.Get("成功"), completedSummary);
            Assert.DoesNotContain(EngineLocalization.Get("正在收尾…"), completedSummary);
            fixture.Session.StopFlow();
            fixture.View.StopFlowCommand.Execute(null);
            Assert.Equal(completedSummary, fixture.View.logTextBox.Text);
        });
    }

    [Theory]
    [InlineData(PostProcessFailurePolicy.Required, FlowFinalOutcome.Failed, false)]
    [InlineData(PostProcessFailurePolicy.Warning, FlowFinalOutcome.SucceededWithWarnings, true)]
    public void WorkspaceShowsTheFinalOutcomeBeforeNotifyingObservers(
        PostProcessFailurePolicy policy, FlowFinalOutcome outcome, bool succeeded)
    {
        WithFixture(fixture =>
        {
            var template = new TemplateModel<FlowParam>("Final result", new FlowParam { Id = 709, FlowKey = "final" });
            var (start, sink) = fixture.CreateMainGraph(template);
            var manager = fixture.Manager;
            var view = manager.View;
            template.Value.DataBase64 = Convert.ToBase64String(view.STNodeEditorMain.GetCanvasData());
            view.SetDocumentBaseline(template.Value);
            var notifications = new List<(FlowRunFinalizedData result, string summary, double progress)>();
            view.RunFinalized += (_, result) => notifications.Add((result, view.logTextBox.Text, manager.BatchProgress));
            fixture.PreProcess.Release.SetResult(true);
            var run = manager.RunFlowAsync();
            fixture.Run = run;
            var deadline = TimeSpan.FromSeconds(8);
            PumpUntil(Task.WhenAny(sink.Started.Task, run).WaitAsync(deadline));
            Assert.True(sink.Started.Task.IsCompletedSuccessfully);
            start.Complete(sink.Started.Task.Result);
            PumpUntil(Task.WhenAny(fixture.PostProcess.Entered.Task, run).WaitAsync(deadline));
            Assert.True(fixture.PostProcess.Entered.Task.IsCompletedSuccessfully);
            Assert.True(manager.BatchProgress < 100);
            Assert.Contains(EngineLocalization.Get("正在收尾…"), view.logTextBox.Text);
            Assert.Empty(notifications);

            DateTime now = DateTime.UtcNow;
            fixture.PostProcess.Release.SetResult([new PostProcessExecutionResult("archive", "Test", policy,
                PostProcessExecutionStatus.ReturnedFalse, "write failed", now, now)]);
            PumpUntil(run.WaitAsync(deadline));
            var final = Assert.IsType<FlowRunFinalizedData>(run.Result);
            var notification = Assert.Single(notifications);
            Assert.Same(final, notification.result);
            Assert.True(final.EngineResult.Succeeded);
            Assert.Equal(outcome, final.FinalOutcome);
            Assert.Equal(succeeded, final.Succeeded);
            Assert.Equal(100, notification.progress);
            Assert.Equal(view.logTextBox.Text, notification.summary);
            Assert.Contains(FlowFinalOutcomeResolver.GetDisplayName(outcome.ToString()), notification.summary);
            Assert.Contains("archive", notification.summary);
            Assert.Contains("write failed", notification.summary);
            Assert.DoesNotContain(EngineLocalization.Get("正在收尾…"), notification.summary);
            Assert.Equal(final.Message, FlowJob.CreateJobResult(final).Message);
        });
    }

    [Fact]
    public void StoppingAnActiveRunPreservesTheWaitForAnObservedNodeEnd()
    {
        WithFixture(fixture =>
        {
            var journal = new FlowExecutionJournalCoordinatorTests.RecordingJournal();
            using var coordinator = new FlowExecutionJournalCoordinator(() => journal);
            typeof(FlowExecutionSession).GetField("_journalCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(fixture.Session, coordinator);
            var drain = (AsyncOperationDrain)typeof(FlowExecutionSession).GetField("_pendingNodeExecutionDrain", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(fixture.Session)!;
            var generationField = typeof(FlowExecutionSession).GetField("_executionGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!;
            TimeSpan deadline = TimeSpan.FromSeconds(10);

            Task<FlowRunFinalizedData?> run = fixture.Session.RunFlowAsync();
            fixture.Run = run;
            fixture.PreProcess.Release.SetResult(true);
            PumpUntil(fixture.Sink.Started.Task.WaitAsync(deadline));
            string serialNumber = fixture.Sink.Started.Task.Result.SerialNumber;
            long generation = (long)generationField.GetValue(fixture.Session)!;
            const string messageId = "stopping-node";
            fixture.Start.nodeRunEvent.Invoke(fixture.Start, new FlowEngineNodeRunEventArgs { SerialNumber = serialNumber, SendMsgId = messageId });
            Assert.False(drain.WaitAsync(TimeSpan.Zero, generation).GetAwaiter().GetResult());

            fixture.Session.StopFlow();
            Assert.True(fixture.Session.IsStopRequested);
            Assert.False(drain.WaitAsync(TimeSpan.Zero, generation).GetAwaiter().GetResult());
            fixture.Start.nodeEndEvent.Invoke(fixture.Start, new FlowEngineNodeEndEventArgs
            {
                SerialNumber = serialNumber,
                RecvMsgId = messageId,
                RecvStatusCode = -4,
                FailureKind = FlowFailureKind.Canceled,
            });
            Assert.True(drain.WaitAsync(TimeSpan.Zero, generation).GetAwaiter().GetResult());

            fixture.PostProcess.Release.SetResult([]);
            PumpUntil(run.WaitAsync(deadline));
            Assert.Equal(FlowFinalOutcome.Canceled, Assert.IsType<FlowRunFinalizedData>(run.Result).FinalOutcome);
            Assert.Equal("Canceled", journal.CompletedAttempt?.Outcome);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RunExitPersistsTheKnownOutcomeOrRecordsEarlyTermination(bool preProcessSucceeded)
    {
        WithFixture(fixture =>
        {
            var journal = new FlowExecutionJournalCoordinatorTests.RecordingJournal
            {
                CompleteRunFailuresBeforeSuccess = preProcessSucceeded ? 2 : 0,
            };
            using var coordinator = new FlowExecutionJournalCoordinator(() => journal);
            typeof(FlowExecutionSession).GetField("_journalCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(fixture.Session, coordinator);

            var run = fixture.Session.RunFlowAsync();
            fixture.Run = run;
            PumpUntil(Task.WhenAny(fixture.PreProcess.Entered.Task, run));
            Assert.True(fixture.PreProcess.Entered.Task.IsCompleted, fixture.View.logTextBox.Text);
            fixture.PreProcess.Release.SetResult(preProcessSucceeded);
            if (preProcessSucceeded)
            {
                PumpUntil(Task.WhenAny(fixture.Sink.Started.Task, run));
                Assert.True(fixture.Sink.Started.Task.IsCompleted, fixture.View.logTextBox.Text);
                fixture.Start.Complete(fixture.Sink.Started.Task.Result);
                fixture.PostProcess.Release.SetResult([]);
            }
            if (preProcessSucceeded)
            {
                PumpUntil(run);
                FlowRunFinalizedData result = Assert.IsType<FlowRunFinalizedData>(run.Result);
                Assert.Equal(FlowFinalOutcome.Succeeded, result.FinalOutcome);
                Assert.Equal(3, journal.CompletionRequests.Count);
                var finalized = Assert.Single(journal.Events, item => item.EventType == "RunFinalized");
                var expected = (
                    FlowStatus.Completed,
                    journal.CompletionRequests[0].ElapsedMs,
                    (FlowFinalOutcome?)FlowFinalOutcome.Succeeded,
                    (DateTime?)finalized.OccurredTimeUtc);
                Assert.All(journal.CompletionRequests, request => Assert.Equal(expected, request));
                Assert.Equal(FlowFinalOutcome.Succeeded, journal.CompletedRun?.FinalOutcome);
                Assert.Equal(finalized.OccurredTimeUtc, journal.CompletedRun?.CompletedTimeUtc);
                Assert.Equal(finalized.OccurredTimeUtc, result.FinalizedTimeUtc);
                Assert.DoesNotContain(journal.Events, item => item.EventType == "RunEndedBeforeFinalization");
                Assert.Empty(journal.Incidents);
            }
            else
            {
                var rejection = Assert.Throws<FlowStartRejectedException>(() => PumpUntil(run));
                fixture.Run = null;
                Assert.Equal(fixture.View.logTextBox.Text, rejection.Message);
                Assert.False(fixture.Sink.Started.Task.IsCompleted);
                Assert.Single(journal.CompletionRequests);
                Assert.Equal(FlowStatus.Failed, journal.CompletedRun?.Status);
                Assert.Equal(FlowFinalOutcome.Failed, journal.CompletedRun?.FinalOutcome);
                var ended = Assert.Single(journal.Events, item => item.EventType == "RunEndedBeforeFinalization");
                Assert.Equal(ended.OccurredTimeUtc, journal.CompletedRun?.CompletedTimeUtc);
                Assert.Equal(nameof(FlowStatus.Failed), ended.Code);
                var action = Assert.Single(PreProcessManager.GetInstance().Processes, item => ReferenceEquals(item.Process, fixture.PreProcess));
                Assert.Contains($"({action.DisplayName})", ended.Message);
                Assert.Equal(ended.Message, fixture.View.logTextBox.Text);
                var incident = Assert.Single(journal.Incidents);
                Assert.Equal(ended.RunRecordId, incident.RunRecordId);
                Assert.Equal("PreProcessFailed", incident.Kind);
                Assert.Equal("Error", incident.Severity);
                Assert.Equal(FlowIncidentStates.Open, incident.State);
                Assert.Equal(ended.Message, incident.Summary);
                Assert.Null(incident.AttemptId);
            }
        });
    }

    [Fact]
    public void SharedExecutionPersistsExplicitTimeoutWithTheOriginalMessageId()
    {
        WithFixture(fixture =>
        {
            var journal = new FlowExecutionJournalCoordinatorTests.RecordingJournal();
            using var coordinator = new FlowExecutionJournalCoordinator(() => journal);
            typeof(FlowExecutionSession).GetField("_journalCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(fixture.Session, coordinator);
            const string reason = "Synthetic response timeout";
            string messageId = Guid.NewGuid().ToString("N");
            try
            {
                fixture.PreProcess.Release.SetResult(true);
                var run = fixture.Session.RunFlowAsync();
                fixture.Run = run;
                PumpUntil(Task.WhenAny(fixture.Sink.Started.Task, run));
                Assert.True(fixture.Sink.Started.Task.IsCompleted, fixture.View.logTextBox.Text);
                CVStartCFC action = fixture.Sink.Started.Task.Result;
                fixture.Start.nodeRunEvent.Invoke(fixture.Start, new FlowEngineNodeRunEventArgs
                {
                    SerialNumber = action.SerialNumber, SendMsgId = messageId,
                });
                fixture.Start.nodeEndEvent.Invoke(fixture.Start, new FlowEngineNodeEndEventArgs
                {
                    SerialNumber = action.SerialNumber, RecvMsgId = messageId, RecvStatusCode = -2,
                    RecvStatusMessage = reason, FailureKind = FlowFailureKind.Timeout,
                });
                fixture.Start.Complete(action);
                fixture.PostProcess.Release.SetResult([]);
                PumpUntil(run);
                Assert.True(FlowNodeRecordDataBaseHelper.FlushPendingWrites(TimeSpan.FromSeconds(5)));

                FlowNodeMessage message = Assert.Single(
                    FlowNodeRecordDataBaseHelper.GetMessagesByRun(0, action.SerialNumber), item => item.MsgId == messageId);
                Assert.Equal(FlowMessageState.Timeout, message.State);
                Assert.Equal(-2, message.StatusCode);
                Assert.Equal(reason, message.StatusMessage);
                Assert.Equal("TimedOut", journal.CompletedAttempt?.Outcome);
                Assert.Equal("NodeTimeout", Assert.Single(journal.Incidents).Kind);
            }
            finally
            {
                FlowNodeRecordDataBaseHelper.DeleteAnalysisForNodeId(fixture.Start.NodeID);
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StoppingWhilePreProcessingWaitsKeepsGraphLockedUntilItReturns(bool originallyEditable)
    {
        WithFixture(fixture =>
        {
            fixture.View.STNodeEditorMain.EnableEdit = originallyEditable;
            var nextAction = new ControlledPreProcess();
            nextAction.Release.SetResult(true);
            PreProcessManager.GetInstance().Processes.Add(new PreProcessAction(nextAction) { IsEnabled = true });
            Task<FlowRunFinalizedData?> run = fixture.Session.RunFlowAsync();
            fixture.Run = run;
            PumpUntil(Task.WhenAny(fixture.PreProcess.Entered.Task, run));
            Assert.True(fixture.PreProcess.Entered.Task.IsCompleted);
            AssertExecutionControls(fixture.View, active: true, stopping: false, indeterminate: true);
            string preparingSummary = fixture.View.logTextBox.Text;

            fixture.View.StopFlowCommand.Execute(null);
            Assert.False(run.IsCompleted);
            fixture.AssertEditingBlocked();
            AssertExecutionControls(fixture.View, active: true, stopping: true, indeterminate: true);
            Assert.Equal(preparingSummary, fixture.View.logTextBox.Text);
            Assert.NotEqual(ColorVision.Engine.Properties.Resources.ExecutionCancelled, fixture.View.logTextBox.Text);
            fixture.PreProcess.Release.SetResult(true);
            PumpUntil(run);

            Assert.False(nextAction.Entered.Task.IsCompleted);
            Assert.Null(run.Result);
            Assert.False(fixture.Sink.Started.Task.IsCompleted);
            Assert.False(fixture.PostProcess.Entered.Task.IsCompleted);
            Assert.False(fixture.View.IsExecutionActive);
            Assert.Equal(originallyEditable, fixture.View.STNodeEditorMain.EnableEdit);
            AssertExecutionControls(fixture.View, active: false, stopping: false, indeterminate: true);
            Assert.Equal(ColorVision.Engine.Properties.Resources.ExecutionCancelled, fixture.View.logTextBox.Text);
        });
    }

    [Fact]
    public void CommandRunLocksTheCanvasAndWorkspaceStopWaitsForTheActualRun()
    {
        WithFixture(fixture =>
        {
            var view = fixture.Manager.View;
            var template = new TemplateModel<FlowParam>("Command", new FlowParam { Id = 792, FlowKey = "command" });
            var (start, _) = fixture.CreateMainGraph(template);
            view.STNodeEditorMain.EnableEdit = true;
            start.DispatchCommand(ActionTypeEnum.Start, "external");
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("external"));
            Assert.True(view.IsExecutionActive);
            Assert.False(view.STNodeEditorMain.EnableEdit);
            Assert.True(view.StopFlowCommand.CanExecute(null));
            Assert.False(view.RunFlowCommand.CanExecute(null));
            Assert.Null(fixture.MainSession.RunFlowAsync().GetAwaiter().GetResult());
            view.StopFlowCommand.Execute(null);
            Task stopped = fixture.MainSession.StopAndWaitForSettlementAsync();
            PumpUntil(stopped.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(FlowStatus.Canceled, action.TerminalResult.Status);
            Assert.Contains(EngineLocalization.Get("已取消"), view.logTextBox.Text);
            Assert.False(start.Running);
            Assert.False(view.IsExecutionActive);
            PumpUntil(view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task);
            Assert.True(view.STNodeEditorMain.EnableEdit);
            Assert.True(view.RunFlowCommand.CanExecute(null));
            Assert.False(fixture.PreProcess.Entered.Task.IsCompleted);
        });
    }

    [Fact]
    public void LateWorkspaceStopShowsTheCommittedDirectResult()
    {
        WithFixture(fixture =>
        {
            var view = fixture.Manager.View;
            var template = new TemplateModel<FlowParam>("Direct", new FlowParam { Id = 793 });
            var (start, _) = fixture.CreateMainGraph(template);
            start.DispatchCommand(ActionTypeEnum.Start, "direct");
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("direct"));
            using var pendingNotification = action.DeferFlowCompletionNotification();
            start.Complete(action);
            Assert.True(action.TerminalResult.Succeeded);
            Assert.True(view.IsExecutionActive);

            PumpUntil(fixture.MainSession.StopAndWaitForSettlementAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(view.IsExecutionActive);
            Assert.Contains(EngineLocalization.Get("成功"), view.logTextBox.Text);
            Assert.DoesNotContain(EngineLocalization.Get("已取消"), view.logTextBox.Text);
            Assert.False(fixture.PostProcess.Entered.Task.IsCompleted);
        });
    }

    [Fact]
    public void BackgroundEngineNotificationsRefreshBindingsFromCurrentStateAndIdleStopPreservesSummary()
    {
        WithFixture(fixture =>
        {
            ViewFlow view = fixture.Manager.View;
            view.ShowExecutionSummary("Previous run completed");
            AssertExecutionControls(view, active: false, stopping: false, indeterminate: true);

            var template = new TemplateModel<FlowParam>("Notifications", new FlowParam { Id = 792, FlowKey = "notifications" });
            var (start, _) = fixture.CreateMainGraph(template);
            var engine = fixture.Manager.FlowEngineControl;
            var first = Task.Run(() => engine.StartAsync(start.NodeName, "first")).GetAwaiter().GetResult();
            Assert.True(first.Started);
            AssertExecutionControls(view, active: true, stopping: false, indeterminate: false, DispatcherPriority.Render);
            Assert.Equal(0, view.ProgressBar1.Value);
            fixture.Manager.BatchProgress = 42;
            Assert.Equal(42, view.ProgressBar1.Value);
            Assert.False(view.ProgressBar1.IsIndeterminate);

            // Queue stale transitions without pumping; both notifications must present the final current state.
            Task.Run(async () =>
            {
                engine.Stop();
                await first.Completion;
                var next = await engine.StartAsync(start.NodeName, "next");
                Assert.True(next.Started);
                engine.Stop();
                await next.Completion;
            }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            AssertExecutionControls(view, active: false, stopping: false, indeterminate: true, DispatcherPriority.Render);
            view.StopFlowCommand.Execute(null);
            Assert.Equal("Previous run completed", view.logTextBox.Text);
        });
    }

    [Fact]
    public void CopilotCannotMutateWhileSessionIsActiveWithoutRunningGraphOrEditorIsReadOnly()
    {
        WithFixture(fixture =>
        {
            ViewFlow view = fixture.Manager.View;
            var session = (FlowExecutionSession)typeof(ViewFlow).GetField("_executionSession", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            var lifecycle = (FlowRunLifecycleGate)typeof(FlowExecutionSession).GetField("_runLifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
            using var cancellation = new CancellationTokenSource();
            Assert.True(lifecycle.TryBegin("SN-COPILOT-EDITING", cancellation, false));
            try
            {
                Assert.False(fixture.Manager.FlowEngineControl.IsRunning);
                Assert.Contains("running", Assert.Throws<InvalidOperationException>(() =>
                    fixture.Manager.Copilot.AddCopilotFlowNode("must-not-be-created", 0, 0, null)).Message);
                session.StopFlow();
                Assert.Contains("running", Assert.Throws<InvalidOperationException>(() =>
                    fixture.Manager.Copilot.SetCopilotFlowNodeProperty("must-not-be-found", "Title", "Changed", null)).Message);
                Assert.Empty(view.STNodeEditorMain.Nodes.Cast<STNode>());
            }
            finally
            {
                lifecycle.Complete("SN-COPILOT-EDITING");
            }
            view.STNodeEditorMain.EnableEdit = false;
            Assert.Contains("read-only", Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.AddCopilotFlowNode("must-not-be-created", 0, 0, null)).Message);
        });
    }

    [Fact]
    public void CopilotCameraAdditionKeepsConstructorDefaultsUnlessInheritanceIsRequested()
    {
        WithFixture(fixture =>
        {
            using var camera = new CurrentCameraDefaultsScope();
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.LoadAssembly(typeof(LocalCameraNode).Assembly);
            string typeKey = $"{typeof(LocalCameraNode).Module.Name}|{nameof(LocalCameraNode)}";
            string revision = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision;

            var preview = fixture.Manager.Copilot.PreviewCopilotFlowNodeAddition(typeKey, 31, 47, revision);

            Assert.Null(preview.CameraDefaults);
            Assert.Null(preview.CameraDefaultsFingerprint);
            Assert.Empty(editor.Nodes.Cast<STNode>());
            var applied = fixture.Manager.Copilot.AddCopilotFlowNode(typeKey, 31, 47, revision);
            var node = Assert.Single(editor.Nodes.OfType<LocalCameraNode>());
            Assert.Equal(100f, node.ExpTime);
            Assert.Equal(0f, node.Gain);
            Assert.Equal(1, node.AvgCount);
            Assert.Equal(CVImageFlipMode.None, node.FlipMode);
            Assert.Empty(node.CalibTempName);
            Assert.All(applied.Nodes, item =>
            {
                Assert.Null(item.CameraDefaults);
                Assert.Null(item.CameraDefaultsFingerprint);
            });
        });
    }

    [Fact]
    public void CopilotCameraAdditionPreviewsEffectiveDefaultsAndAppliesOnlyTheReviewedValues()
    {
        WithFixture(fixture =>
        {
            using var camera = new CurrentCameraDefaultsScope();
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.LoadAssembly(typeof(LocalCameraNode).Assembly);
            string typeKey = $"{typeof(LocalCameraNode).Module.Name}|{nameof(LocalCameraNode)}";
            string revision = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision;
            byte[] canvas = editor.GetCanvasData();
            var catalog = fixture.Manager.Copilot.CaptureCopilotFlowNodeCatalog(nameof(LocalCameraNode), 100);
            var cameraType = Assert.Single(catalog.NodeTypes.Where(item => item.TypeKey == typeKey));
            Assert.True(cameraType.CanInheritCameraDefaults);
            Assert.Empty(cameraType.AlgorithmHelpTopicId);
            var algorithmCatalog = fixture.Manager.Copilot.CaptureCopilotFlowNodeCatalog(nameof(LocalGridDistortionNode), 100);
            var algorithmType = Assert.Single(algorithmCatalog.NodeTypes);
            Assert.Equal(typeof(LocalGridDistortionNode).FullName, algorithmType.RuntimeType);
            Assert.Equal("algorithms.grid-distortion", algorithmType.AlgorithmHelpTopicId);

            var preview = fixture.Manager.Copilot.PreviewCopilotFlowNodeAddition(typeKey, 31, 47, revision, inheritCameraDefaults: true);
            var defaults = Assert.IsType<CopilotFlowCameraDefaults>(preview.CameraDefaults);
            Assert.Equal(camera.Camera.Code, defaults.DeviceCode);
            Assert.Equal(new[] { 800f }, defaults.ExposureMilliseconds);
            Assert.Equal(7f, defaults.Gain);
            Assert.Equal(4, defaults.AverageCount);
            Assert.Equal("XY", defaults.FlipMode);
            Assert.Equal("calibration-template", defaults.CalibrationTemplateName);
            Assert.False(string.IsNullOrWhiteSpace(preview.CameraDefaultsFingerprint));
            Assert.Equal(canvas, editor.GetCanvasData());
            Assert.Equal(revision, fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision);

            // These source values do not affect the single-exposure node or the calibration group's effective gain.
            camera.Display.ExpTimeR = 999;
            camera.Display.Gain = 99;
            var repeatedPreview = fixture.Manager.Copilot.PreviewCopilotFlowNodeAddition(typeKey, 90, 120, revision, inheritCameraDefaults: true);
            Assert.Equal(preview.CameraDefaultsFingerprint, repeatedPreview.CameraDefaultsFingerprint);
            fixture.Manager.Copilot.AddCopilotFlowNode(typeKey, 31, 47, revision,
                inheritCameraDefaults: true, cameraDefaultsFingerprint: preview.CameraDefaultsFingerprint);

            var node = Assert.Single(editor.Nodes.OfType<LocalCameraNode>());
            Assert.Equal(camera.Camera.Code, node.DeviceCode);
            Assert.Equal(800f, node.ExpTime);
            Assert.Equal(7f, node.Gain);
            Assert.Equal(4, node.AvgCount);
            Assert.Equal(CVImageFlipMode.XY, node.FlipMode);
            Assert.Equal("calibration-template", node.CalibTempName);
            Assert.Equal(31, node.Left);
            Assert.Equal(47, node.Top);
        });
    }

    [Fact]
    public void CopilotCameraAdditionRejectsCameraChangesDuringApprovalWithoutChangingTheCanvas()
    {
        WithFixture(fixture =>
        {
            using var camera = new CurrentCameraDefaultsScope();
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.LoadAssembly(typeof(LocalCameraNode).Assembly);
            string typeKey = $"{typeof(LocalCameraNode).Module.Name}|{nameof(LocalCameraNode)}";
            string revision = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision;
            byte[] canvas = editor.GetCanvasData();
            var preview = fixture.Manager.Copilot.PreviewCopilotFlowNodeAddition(typeKey, 31, 47, revision, inheritCameraDefaults: true);
            camera.Display.ExpTime = 1600;

            Assert.Equal(revision, fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision);
            Assert.Contains("changed after preview", Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.AddCopilotFlowNode(typeKey, 31, 47, revision,
                    inheritCameraDefaults: true, cameraDefaultsFingerprint: preview.CameraDefaultsFingerprint)).Message);
            Assert.Equal(canvas, editor.GetCanvasData());
            Assert.Empty(editor.Nodes.Cast<STNode>());
        });
    }

    [Fact]
    public void CopilotCameraAdditionRejectsMissingApprovalAndUnavailableOrInvalidDefaults()
    {
        WithFixture(fixture =>
        {
            using var camera = new CurrentCameraDefaultsScope();
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.LoadAssembly(typeof(LocalCameraNode).Assembly);
            string typeKey = $"{typeof(LocalCameraNode).Module.Name}|{nameof(LocalCameraNode)}";
            string revision = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision;
            byte[] canvas = editor.GetCanvasData();

            Assert.Contains("provide their fingerprint", Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.AddCopilotFlowNode(typeKey, 0, 0, revision, inheritCameraDefaults: true)).Message);
            Assert.Contains("requires inheritCameraDefaults=true", Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.AddCopilotFlowNode(typeKey, 0, 0, revision, cameraDefaultsFingerprint: "unexpected")).Message);
            Assert.Contains("requires inheritCameraDefaults=true", Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.PreviewCopilotFlowNodeAddition(typeKey, 0, 0, revision, cameraDefaultsFingerprint: "unexpected")).Message);
            string imageTypeKey = $"{typeof(LocalImageNode).Module.Name}|{nameof(LocalImageNode)}";
            Assert.Contains("does not support", Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.PreviewCopilotFlowNodeAddition(imageTypeKey, 0, 0, revision, inheritCameraDefaults: true)).Message);
            camera.Display.ExpTime = double.NaN;
            Assert.Contains("valid acquisition defaults", Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.PreviewCopilotFlowNodeAddition(typeKey, 0, 0, revision, inheritCameraDefaults: true)).Message);
            camera.Manager.DeviceServices.Clear();
            Assert.Contains("No available camera", Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.PreviewCopilotFlowNodeAddition(typeKey, 0, 0, revision, inheritCameraDefaults: true)).Message);
            Assert.Equal(canvas, editor.GetCanvasData());
            Assert.Empty(editor.Nodes.Cast<STNode>());
        });
    }

    [Fact]
    public void CopilotPropertyEditingPreservesTimerStateWithoutReloadingTheNode()
    {
        WithFixture(fixture =>
        {
            var timer = (CVCommonNode)Activator.CreateInstance(typeof(CVCommonNode).Assembly.GetType("FlowEngineLib.simulator.Timer", true)!)!;
            timer.Create();
            timer.Mark = "Keep this timer annotation";
            timer.SetRepeatRegion("copilot-timer-repeat", 3, 1);
            timer.SetRepeatParameterValues(new Dictionary<string, double[]> { ["Time"] = [100, 200, 300] });
            var time = timer.GetType().GetProperty("Time")!;
            time.SetValue(timer, 100);
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.Nodes.Add(timer);
            byte[] originalCanvas = editor.GetCanvasData();
            var originalRevision = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision;
            var inputCount = timer.GetAllInputOptions().Length;
            var outputCount = timer.GetAllOutputOptions().Length;

            var preview = fixture.Manager.Copilot.PreviewCopilotFlowNodePropertyChange(timer.NodeID, "Time", "250", originalRevision);

            Assert.Equal("100", preview.OldValue);
            Assert.Equal("250", preview.NewValue);
            Assert.Equal(timer.NodeID, preview.Node.InstanceId);
            Assert.Equal(timer.Mark, preview.Node.Mark);
            Assert.Equal(originalCanvas, editor.GetCanvasData());
            Assert.Equal(100, time.GetValue(timer));

            fixture.Manager.Copilot.SetCopilotFlowNodeProperty(timer.NodeID, "Time", "250", originalRevision);

            Assert.Equal(250, time.GetValue(timer));
            Assert.Equal("Keep this timer annotation", timer.Mark);
            Assert.Equal("copilot-timer-repeat", timer.RepeatRegionId);
            Assert.Equal(3, timer.RepeatCount);
            Assert.Equal(1, timer.RepeatMemberCount);
            Assert.Equal(new double[] { 100, 200, 300 }, timer.RepeatParameterValues["Time"]);
            Assert.Equal(inputCount, timer.GetAllInputOptions().Length);
            Assert.Equal(outputCount, timer.GetAllOutputOptions().Length);
        });
    }

    [Fact]
    public void CopilotPropertyEditingUsesTheTextDescriptorAndRollsBackAFailedSetter()
    {
        WithFixture(fixture =>
        {
            var node = new DescriptorEditingNode();
            node.Create();
            node.Value = 7;
            node.Mark = "Preserve custom node annotation";
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.Nodes.Add(node);
            var revision = fixture.Manager.Copilot.CaptureCopilotFlowSnapshot().Revision;

            var preview = fixture.Manager.Copilot.PreviewCopilotFlowNodePropertyChange(node.NodeID, nameof(node.Value), "units:42", revision);
            Assert.Equal("7", preview.OldValue);
            Assert.Equal("42", preview.NewValue);
            Assert.Equal(7, node.Value);
            fixture.Manager.Copilot.SetCopilotFlowNodeProperty(node.NodeID, nameof(node.Value), "units:42", revision);
            Assert.Equal(42, node.Value);
            byte[] appliedCanvas = editor.GetCanvasData();

            var exception = Assert.Throws<InvalidOperationException>(() =>
                fixture.Manager.Copilot.SetCopilotFlowNodeProperty(node.NodeID, nameof(node.Value), "units:13", null));

            Assert.Contains("The test setter rejected its new value", exception.Message, StringComparison.Ordinal);
            Assert.Equal(42, node.Value);
            Assert.Equal("Preserve custom node annotation", node.Mark);
            Assert.Equal(appliedCanvas, editor.GetCanvasData());
        });
    }

    [Fact]
    public void ReconcilingUnchangedTemplateDuringPreProcessingKeepsRunActiveAndEditingLocked()
    {
        WithFixture(fixture =>
        {
            var template = new TemplateModel<FlowParam>("Running flow", new FlowParam { Id = 704, Name = "Running flow" });
            TemplateFlow.Params.Add(template);
            var (_, sink) = fixture.CreateMainGraph(template);
            ViewFlow view = fixture.Manager.View;
            template.Value.DataBase64 = Convert.ToBase64String(view.STNodeEditorMain.GetCanvasData());
            view.SetDocumentBaseline(template.Value);
            Task<FlowRunFinalizedData?> run = fixture.MainSession.RunFlowAsync();
            fixture.Run = run;
            PumpUntil(Task.WhenAny(fixture.PreProcess.Entered.Task, run));
            Assert.True(fixture.PreProcess.Entered.Task.IsCompleted);
            Assert.False(run.IsCompleted);
            Assert.False(fixture.MainSession.IsStopRequested);
            Assert.False(view.STNodeEditorMain.EnableEdit);
            AssertExecutionControls(view, active: true, stopping: false, indeterminate: true);
            string summary = view.logTextBox.Text;
            STNode[] nodes = view.STNodeEditorMain.Nodes.Cast<STNode>().ToArray();
            var latest = new FlowParam
            {
                Id = template.Id,
                Name = "Renamed running flow",
                DataBase64 = template.Value.DataBase64,
                TemplateRevision = 9,
            };
            template.Value = latest;

            Task reconcile = view.ReconcileTemplatesAsync();

            Assert.True(reconcile.IsCompleted);
            reconcile.GetAwaiter().GetResult();
            Assert.False(run.IsCompleted);
            Assert.False(fixture.MainSession.IsStopRequested);
            Assert.False(view.STNodeEditorMain.EnableEdit);
            Assert.False(view.ClearCommand.CanExecute(null));
            AssertExecutionControls(view, active: true, stopping: false, indeterminate: true);
            Assert.Equal(summary, view.logTextBox.Text);
            Assert.Equal(nodes, view.STNodeEditorMain.Nodes.Cast<STNode>());
            Assert.Same(latest, fixture.Manager.SelectedFlowParam);
            Assert.False(sink.Started.Task.IsCompleted);
            Assert.False(fixture.PostProcess.Entered.Task.IsCompleted);

            fixture.MainSession.StopFlow();
            fixture.PreProcess.Release.SetResult(true);
            PumpUntil(run);
            Assert.Null(run.Result);
            Assert.False(view.IsExecutionActive);
            Assert.True(view.STNodeEditorMain.EnableEdit);
            Assert.False(sink.Started.Task.IsCompleted);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitTemplateRunCannotReplaceActivePreOrPostProcessing(bool postProcessing)
    {
        WithFixture(fixture =>
        {
            var templateA = new TemplateModel<FlowParam>("Active flow", new FlowParam { Id = 705, Name = "Active flow" });
            var templateB = new TemplateModel<FlowParam>("Other flow", new FlowParam { Id = 706, Name = "Other flow" });
            var (start, sink) = fixture.CreateMainGraph(templateA);
            ViewFlow view = fixture.Manager.View;
            templateA.Value.DataBase64 = Convert.ToBase64String(view.STNodeEditorMain.GetCanvasData());
            view.SetDocumentBaseline(templateA.Value);
            Task<FlowRunFinalizedData?> activeRun = fixture.MainSession.RunFlowAsync();
            fixture.Run = activeRun;
            PumpUntil(Task.WhenAny(fixture.PreProcess.Entered.Task, activeRun));
            Assert.True(fixture.PreProcess.Entered.Task.IsCompleted);
            if (postProcessing)
            {
                fixture.PreProcess.Release.SetResult(true);
                PumpUntil(Task.WhenAny(sink.Started.Task, activeRun));
                Assert.True(sink.Started.Task.IsCompleted);
                start.Complete(sink.Started.Task.Result);
                PumpUntil(Task.WhenAny(fixture.PostProcess.Entered.Task, activeRun));
                Assert.True(fixture.PostProcess.Entered.Task.IsCompleted);
            }
            string summary = view.logTextBox.Text;
            STNode[] nodes = view.STNodeEditorMain.Nodes.Cast<STNode>().ToArray();
            byte[] canvas = view.STNodeEditorMain.GetCanvasData();
            Assert.False(activeRun.IsCompleted);
            Assert.False(fixture.MainSession.IsStopRequested);

            start.DispatchCommand(ActionTypeEnum.Start, "competing-command");
            Assert.False(start.Running);
            Assert.False(view.FlowEngineControl.IsRunning);
            Task<FlowRunFinalizedData?> duplicate = fixture.Manager.RunFlowAsync(templateB);
            Assert.True(duplicate.IsCompleted);
            Assert.Null(duplicate.GetAwaiter().GetResult());

            Assert.False(activeRun.IsCompleted);
            Assert.False(fixture.MainSession.IsStopRequested);
            Assert.Same(templateA.Value, fixture.Manager.SelectedFlowParam);
            Assert.Equal(templateA.Id, fixture.MainSession.RequestedTemplateId);
            Assert.Equal(nodes, view.STNodeEditorMain.Nodes.Cast<STNode>());
            Assert.Equal(canvas, view.STNodeEditorMain.GetCanvasData());
            Assert.Equal(summary, view.logTextBox.Text);
            Assert.False(view.STNodeEditorMain.EnableEdit);
            AssertExecutionControls(view, active: true, stopping: false, indeterminate: true);

            if (postProcessing)
            {
                fixture.PostProcess.Release.SetResult([]);
                PumpUntil(activeRun);
                Assert.Equal(FlowFinalOutcome.Succeeded, activeRun.Result!.FinalOutcome);
            }
            else
            {
                fixture.MainSession.StopFlow();
                fixture.PreProcess.Release.SetResult(true);
                PumpUntil(activeRun);
                Assert.Null(activeRun.Result);
                Assert.False(sink.Started.Task.IsCompleted);
            }
            Assert.True(view.STNodeEditorMain.EnableEdit);
        });
    }

    [Fact]
    public void TemplateSelectionReservesAllRunEntrypointsAndExpiredSelectionReleasesReservation()
    {
        WithFixture(fixture =>
        {
            var templateA = new TemplateModel<FlowParam>("Current flow", new FlowParam { Id = 707, Name = "Current flow" });
            var templateB = new TemplateModel<FlowParam>("Pending flow", new FlowParam { Id = 708, Name = "Pending flow" });
            var templateC = new TemplateModel<FlowParam>("Competing flow", new FlowParam { Id = 709, Name = "Competing flow" });
            var (_, sink) = fixture.CreateMainGraph(templateA);
            ViewFlow view = fixture.Manager.View;
            templateA.Value.DataBase64 = Convert.ToBase64String(view.STNodeEditorMain.GetCanvasData());
            view.SetDocumentBaseline(templateA.Value);
            var workspaceField = typeof(FlowExecutionSession).GetField("_templateWorkspace", BindingFlags.Instance | BindingFlags.NonPublic)!;
            ((FlowTemplateWorkspaceController)workspaceField.GetValue(fixture.MainSession)!).Dispose();
            var releaseSelection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int closeCalls = 0;
            var workspace = new FlowTemplateWorkspaceController(fixture.Manager, view,
                () => { closeCalls++; return releaseSelection.Task; },
                () => { }, () => { }, _ => { }, _ => { }, () => false);
            workspaceField.SetValue(fixture.MainSession, workspace);
            workspace.AdoptSavedCanvas(templateA);
            var refreshGate = (FlowTemplateRefreshGate)typeof(FlowTemplateWorkspaceController)
                .GetField("_refreshGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(workspace)!;
            view.ShowExecutionSummary("Previous result");
            STNode[] nodes = view.STNodeEditorMain.Nodes.Cast<STNode>().ToArray();
            Task<FlowRunFinalizedData?> first = fixture.Manager.RunFlowAsync(templateB);
            fixture.Run = first;
            try
            {
                Assert.Equal(1, closeCalls);
                Assert.False(first.IsCompleted);
                Assert.False(fixture.MainSession.IsRunActive);
                Assert.False(fixture.MainSession.IsStopRequested);
                long generation = refreshGate.Generation;

                Task<FlowRunFinalizedData?> competing = fixture.Manager.RunFlowAsync(templateC);
                Assert.True(competing.IsCompleted);
                Assert.Null(competing.GetAwaiter().GetResult());
                Task<FlowRunFinalizedData?> current = fixture.MainSession.RunFlowAsync();
                Assert.True(current.IsCompleted);
                Assert.Null(current.GetAwaiter().GetResult());
                view.RunFlowCommand.Execute(null);

                Assert.Equal(generation, refreshGate.Generation);
                Assert.Equal(templateB.Id, workspace.RequestedTemplateId);
                Assert.Equal(1, closeCalls);
                Assert.Equal(nodes, view.STNodeEditorMain.Nodes.Cast<STNode>());
                Assert.Equal("Previous result", view.logTextBox.Text);
                Assert.False(first.IsCompleted);
                Assert.False(fixture.PreProcess.Entered.Task.IsCompleted);
                Assert.False(fixture.MainSession.IsStopRequested);
            }
            finally
            {
                // Invalidate the pending selection without ever loading its synthetic template.
                workspace.AdoptSavedCanvas(templateA);
                releaseSelection.TrySetResult();
            }
            var failure = Assert.Throws<FlowStartRejectedException>(() => PumpUntil(first));
            fixture.Run = null;
            Assert.Equal(view.logTextBox.Text, failure.Message);

            Task<FlowRunFinalizedData?> retry = fixture.MainSession.RunFlowAsync();
            fixture.Run = retry;
            PumpUntil(Task.WhenAny(fixture.PreProcess.Entered.Task, retry));
            Assert.True(fixture.PreProcess.Entered.Task.IsCompleted);
            Assert.False(retry.IsCompleted);
            Assert.False(fixture.MainSession.IsStopRequested);
            Assert.False(view.STNodeEditorMain.EnableEdit);
            fixture.MainSession.StopFlow();
            fixture.PreProcess.Release.SetResult(true);
            PumpUntil(retry);
            Assert.Null(retry.Result);
            Assert.False(sink.Started.Task.IsCompleted);
            Assert.True(view.STNodeEditorMain.EnableEdit);
        });
    }

    [Fact]
    public void WorkspaceApiReportsMissingStartWithoutAModalDialogOrBatch()
    {
        WithFixture(fixture =>
        {
            var manager = fixture.Manager;
            var template = new TemplateModel<FlowParam>("Missing start", new FlowParam { Id = 847 });
            var (start, _) = fixture.CreateMainGraph(template);
            manager.View.STNodeEditorMain.Nodes.Remove(start);
            bool record = false;
            manager.BatchRecord += (_, _) => record = true;
            var failure = Assert.Throws<FlowStartRejectedException>(() => PumpUntil(manager.RunFlowAsync()));
            Assert.Equal(ColorVision.Engine.Properties.Resources.WorkflowStartNodeNotFound_RunFailed, failure.Message);
            Assert.Equal(failure.Message, manager.View.logTextBox.Text);
            Assert.False(record);
            Assert.False(manager.View.IsExecutionActive);
            Assert.False(fixture.PreProcess.Entered.Task.IsCompleted);
        });
    }

    [Fact]
    public void ExplicitTemplateRunRejectsDirtyWorkspaceWithoutRunningOrReplacingIt()
    {
        WithFixture(fixture =>
        {
            var templateA = new TemplateModel<FlowParam>("A", new FlowParam { Id = 701, Name = "A" });
            var templateB = new TemplateModel<FlowParam>("B", new FlowParam { Id = 702, Name = "B" });
            var (start, sink) = fixture.CreateMainGraph(templateA);
            STNodeEditor editor = fixture.Manager.View.STNodeEditorMain;
            editor.ExecuteEditTransaction("Move unsaved node", () => start.Left += 80);
            Assert.True(editor.IsModified);
            Assert.True(editor.CanUndo);
            STNode[] nodes = editor.Nodes.Cast<STNode>().ToArray();
            byte[] canvas = editor.GetCanvasData();

            Task<FlowRunFinalizedData?> run = fixture.Manager.RunFlowAsync(templateB);
            fixture.Run = run;
            Assert.True(run.IsCompleted);
            var failure = Assert.Throws<FlowStartRejectedException>(() => run.GetAwaiter().GetResult());
            fixture.Run = null;
            Assert.Equal(fixture.Manager.View.logTextBox.Text, failure.Message);

            Assert.Equal(nodes, editor.Nodes.Cast<STNode>().ToArray());
            Assert.Equal(canvas, editor.GetCanvasData());
            Assert.True(editor.IsModified);
            Assert.True(editor.CanUndo);
            Assert.Same(templateA.Value, fixture.Manager.SelectedFlowParam);
            Assert.False(fixture.Manager.View.IsExecutionActive);
            Assert.False(fixture.PreProcess.Entered.Task.IsCompleted);
            Assert.False(sink.Started.Task.IsCompleted);
            Assert.False(fixture.PostProcess.Entered.Task.IsCompleted);
        });
    }

    [Theory]
    [InlineData(FlowFinalOutcome.TimedOut, false)]
    [InlineData(FlowFinalOutcome.Canceled, false)]
    [InlineData(FlowFinalOutcome.Canceled, true)]
    public void ScheduledFlowTimeoutAndInterruptRespectTheEngineAndFinalizationBoundary(FlowFinalOutcome outcome, bool interruptBeforeEngine)
    {
        WithFixture(fixture => PumpUntil(VerifyAsync(fixture, outcome, interruptBeforeEngine)));

        static async Task VerifyAsync(EditingFixture fixture, FlowFinalOutcome outcome, bool interruptBeforeEngine)
        {
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.LoadAssembly(typeof(FlowWaitingTestNode).Assembly);
            var start = new FlowGraphTestStartNode { DeviceCode = string.Empty };
            var sink = new FlowWaitingTestNode();
            start.Create();
            sink.Create();
            editor.Nodes.Add(start);
            editor.Nodes.Add(sink);
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(Assert.Single(sink.GetAllInputOptions())));
            var template = new TemplateModel<FlowParam>("Timed flow", new FlowParam
            {
                Id = 712, FlowKey = "saved-flow-timeout", DataBase64 = Convert.ToBase64String(editor.GetCanvasData())
            });
            TemplateFlow.Params.Add(template);
            fixture.MainSession.AdoptSavedCanvas(template);
            editor.MarkSaved();

            await using var factory = QuartzSchedulerBuilder.Create(builder =>
            {
                builder.ConfigureScheduler(options => options.InstanceName = $"scheduled-timeout-{Guid.NewGuid():N}");
                builder.UseDefaultThreadPool(1);
                builder.UseInMemoryStore(_ => { });
            }).Build();
            var scheduler = await factory.GetScheduler();
            string tasksFile = Path.Combine(Path.GetTempPath(), $"scheduled-timeout-{Guid.NewGuid():N}.json");
            var manager = new QuartzSchedulerManager(scheduler, tasksFile);
            var history = Channel.CreateUnbounded<JobExecutionRecord>();
            manager.Listener = new TaskExecutionListener(manager, record => history.Writer.TryWrite(record));
            manager.Listener.AttachTo(scheduler.ListenerManager);
            var managerInstance = typeof(FlowEngineManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previousManager = managerInstance.GetValue(null);
            managerInstance.SetValue(null, fixture.Manager);
            var finalized = new TaskCompletionSource<FlowRunFinalizedData>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Manager.View.RunFinalized += (_, result) => finalized.TrySetResult(result);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            FlowEngineControl control = fixture.Manager.FlowEngineControl;
            void ObserveStart(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(FlowEngineControl.IsRunning) && control.IsRunning)
                    started.TrySetResult();
            }
            control.PropertyChanged += ObserveStart;
            try
            {
                var job = new SchedulerInfo
                {
                    JobName = "timed-flow", GroupName = "test", JobType = typeof(FlowJob),
                    Config = new FlowJobConfig { FlowKey = template.Value.FlowKey },
                    TimeoutSeconds = outcome == FlowFinalOutcome.TimedOut ? 1 : 0,
                };
                Assert.True((await manager.CreateJob(job)).Success);
                if (!interruptBeforeEngine)
                    fixture.PreProcess.Release.SetResult(true);
                await scheduler.Start();
                if (outcome == FlowFinalOutcome.Canceled)
                {
                    Task interruptPoint = interruptBeforeEngine ? fixture.PreProcess.Entered.Task : started.Task;
                    await interruptPoint.WaitAsync(TimeSpan.FromSeconds(8));
                    Assert.True(await scheduler.Interrupt(new JobKey(job.JobName, job.GroupName)));
                    if (interruptBeforeEngine)
                        fixture.PreProcess.Release.SetResult(true);
                }

                if (!interruptBeforeEngine)
                {
                    await fixture.PostProcess.Entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
                    Assert.False(control.IsRunning);
                    Assert.False(history.Reader.TryRead(out _));
                    fixture.PostProcess.Release.SetResult([]);
                }

                JobExecutionRecord record = await history.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
                Assert.False(record.Success);
                if (interruptBeforeEngine)
                {
                    Assert.False(started.Task.IsCompleted);
                    Assert.False(finalized.Task.IsCompleted);
                    Assert.False(fixture.PostProcess.Entered.Task.IsCompleted);
                    Assert.Contains(ColorVision.Engine.Properties.Resources.ExecutionCancelled, record.Message);
                }
                else
                {
                    FlowRunFinalizedData result = await finalized.Task.WaitAsync(TimeSpan.FromSeconds(8));
                    Assert.Equal(outcome, result.FinalOutcome);
                    Assert.Equal(FlowRunFinalizer.ResolveRecordedStatus(outcome).ToString(), FlowRuntimeActivityRegistry.Capture().LastRunStatus);
                    Assert.Contains(outcome == FlowFinalOutcome.TimedOut ? "Flow execution timed out." : "Flow execution was canceled.", record.Message);
                }
                Assert.False(fixture.Manager.View.IsExecutionActive);
            }
            finally
            {
                control.PropertyChanged -= ObserveStart;
                fixture.MainSession.StopFlow();
                fixture.PreProcess.Release.TrySetResult(true);
                fixture.PostProcess.Release.TrySetResult([]);
                await scheduler.Shutdown(waitForJobsToComplete: true);
                managerInstance.SetValue(null, previousManager);
                File.Delete(tasksFile);
                File.Delete(tasksFile + ".bak");
            }
        }
    }

    [Fact]
    public void OlderPostProcessCannotOverwriteTheLatestRunWithTheSameSerialNumber()
    {
        WithFixture(fixture =>
        {
            TimeSpan deadline = TimeSpan.FromSeconds(10);
            Task<FlowRunFinalizedData?> olderRun = fixture.Session.RunFlowAsync();
            fixture.Run = olderRun;
            fixture.PreProcess.Release.SetResult(true);
            PumpUntil(fixture.Sink.Started.Task.WaitAsync(deadline));
            CVStartCFC olderAction = fixture.Sink.Started.Task.Result;
            fixture.Start.Complete(olderAction);
            PumpUntil(fixture.PostProcess.Entered.Task.WaitAsync(deadline));

            var template = new TemplateModel<FlowParam>("Second flow", new FlowParam { Id = 791, FlowKey = "second-flow" });
            var (start, sink) = fixture.CreateMainGraph(template);
            fixture.Manager.FlowEngineControl.PersistResults = false;
            Task<FlowEngineRun> started = fixture.Manager.FlowEngineControl.StartMeasurementAsync(start.NodeName, olderAction.SerialNumber);
            PumpUntil(started.WaitAsync(deadline));
            Assert.True(started.Result.Started);
            PumpUntil(sink.Started.Task.WaitAsync(deadline));
            Assert.Equal(olderAction.SerialNumber, sink.Started.Task.Result.SerialNumber);
            start.Complete(sink.Started.Task.Result);
            PumpUntil(started.Result.Completion.WaitAsync(deadline));
            FlowRuntimeActivitySnapshot latest = FlowRuntimeActivityRegistry.Capture();
            Assert.Equal(nameof(FlowStatus.Completed), latest.LastRunStatus);

            DateTime now = DateTime.UtcNow;
            fixture.PostProcess.Release.SetResult([new PostProcessExecutionResult("Archive", "Fixture", PostProcessFailurePolicy.Required,
                PostProcessExecutionStatus.ReturnedFalse, "Archive failed", now, now)]);
            PumpUntil(olderRun.WaitAsync(deadline));
            Assert.Equal(FlowFinalOutcome.Failed, Assert.IsType<FlowRunFinalizedData>(olderRun.Result).FinalOutcome);

            FlowRuntimeActivitySnapshot afterFinalization = FlowRuntimeActivityRegistry.Capture();
            Assert.Equal(nameof(FlowStatus.Completed), afterFinalization.LastRunStatus);
            Assert.Equal(latest.LastRunDurationMilliseconds, afterFinalization.LastRunDurationMilliseconds);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScheduledFlowHistoryReportsTheDisconnectedStartNode(bool bindTemplate)
    {
        WithFixture(fixture => PumpUntil(VerifyAsync(fixture, bindTemplate)));

        static async Task VerifyAsync(EditingFixture fixture, bool bindTemplate)
        {
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.LoadAssembly(typeof(CVEndNode).Assembly);
            var start = new FlowGraphTestStartNode { DeviceCode = string.Empty };
            start.Create();
            start.NodeName = "DisconnectedStart";
            editor.Nodes.Add(start);
            var template = new TemplateModel<FlowParam>("Disconnected flow", new FlowParam
            {
                Id = 713, FlowKey = "saved-flow-disconnected", DataBase64 = Convert.ToBase64String(editor.GetCanvasData())
            });
            TemplateFlow.Params.Add(template);
            fixture.MainSession.AdoptSavedCanvas(template);
            editor.MarkSaved();
            fixture.PreProcess.Release.SetResult(true);

            await using var factory = QuartzSchedulerBuilder.Create(builder =>
            {
                builder.ConfigureScheduler(options => options.InstanceName = $"disconnected-flow-{Guid.NewGuid():N}");
                builder.UseDefaultThreadPool(1);
                builder.UseInMemoryStore(_ => { });
            }).Build();
            var scheduler = await factory.GetScheduler();
            string tasksFile = Path.Combine(Path.GetTempPath(), $"disconnected-flow-{Guid.NewGuid():N}.json");
            var manager = new QuartzSchedulerManager(scheduler, tasksFile);
            var history = Channel.CreateUnbounded<JobExecutionRecord>();
            manager.Listener = new TaskExecutionListener(manager, record => history.Writer.TryWrite(record));
            manager.Listener.AttachTo(scheduler.ListenerManager);
            var managerInstance = typeof(FlowEngineManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previousManager = managerInstance.GetValue(null);
            managerInstance.SetValue(null, fixture.Manager);
            try
            {
                var job = new SchedulerInfo { JobName = "disconnected-flow", GroupName = "test", JobType = typeof(FlowJob) };
                if (bindTemplate)
                    job.Config = new FlowJobConfig { FlowKey = template.Value.FlowKey };
                Assert.True((await manager.CreateJob(job)).Success);
                await scheduler.Start();

                JobExecutionRecord record = await history.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));

                Assert.False(record.Success);
                Assert.Contains(start.NodeName, record.Message);
                Assert.Contains(fixture.Manager.View.logTextBox.Text, record.Message);
                Assert.False(fixture.Manager.View.IsExecutionActive);
                Assert.False(fixture.PostProcess.Entered.Task.IsCompleted);
            }
            finally
            {
                await scheduler.Shutdown(waitForJobsToComplete: true);
                managerInstance.SetValue(null, previousManager);
                File.Delete(tasksFile);
                File.Delete(tasksFile + ".bak");
            }
        }
    }

    [Fact]
    public void ScheduledFlowUsesSavedSelectionAndRecordsItsFinalOutcome()
    {
        WithFixture(fixture => PumpUntil(VerifyAsync(fixture)));

        static async Task VerifyAsync(EditingFixture fixture)
        {
            var editor = fixture.Manager.View.STNodeEditorMain;
            editor.LoadAssembly(typeof(CVEndNode).Assembly);
            var start = new FlowGraphTestStartNode { DeviceCode = string.Empty };
            var end = new CVEndNode();
            start.Create();
            end.Create();
            editor.Nodes.Add(start);
            editor.Nodes.Add(end);
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(end.m_in_start));
            var templateA = new TemplateModel<FlowParam>("巡检 A", new FlowParam
            {
                Id = 710, FlowKey = "saved-flow-A", DataBase64 = Convert.ToBase64String(editor.GetCanvasData())
            });
            TemplateFlow.Params.Add(templateA);
            fixture.MainSession.AdoptSavedCanvas(templateA);
            editor.MarkSaved();

            await using var factory = QuartzSchedulerBuilder.Create(builder =>
            {
                builder.ConfigureScheduler(options => options.InstanceName = $"scheduled-flow-{Guid.NewGuid():N}");
                builder.UseDefaultThreadPool(1);
                builder.UseInMemoryStore(_ => { });
            }).Build();
            var scheduler = await factory.GetScheduler();
            string tasksFile = Path.Combine(Path.GetTempPath(), $"scheduled-flow-{Guid.NewGuid():N}.json");
            var manager = new QuartzSchedulerManager(scheduler, tasksFile);
            string taskTypeName = SchedulerPresentation.TaskTypeName(typeof(FlowJob));
            Assert.NotEqual(nameof(FlowJob), taskTypeName);
            manager.Jobs.Add(taskTypeName, typeof(FlowJob));
            var history = Channel.CreateUnbounded<JobExecutionRecord>();
            manager.Listener = new TaskExecutionListener(manager, record => history.Writer.TryWrite(record));
            manager.Listener.AttachTo(scheduler.ListenerManager);
            var managerInstance = typeof(FlowEngineManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previousManager = managerInstance.GetValue(null);
            managerInstance.SetValue(null, fixture.Manager);
            try
            {
                var window = new CreateTask(manager)
                {
                    ShowActivated = false, ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
                };
                try
                {
                    window.Show();
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Assert.Equal(typeof(FlowJob), window.SchedulerInfo.JobType);
                    Assert.False(await window.SaveAsync());
                    var configuration = (StackPanel)window.FindName("StackPanelConfig");
                    var selector = Assert.Single(FindCombos(configuration));
                    selector.SetCurrentValue(ComboBox.SelectedValueProperty, templateA.Value.FlowKey);
                    Assert.Equal(templateA.Key, window.SchedulerInfo.JobName);
                    Assert.True(await window.SaveAsync());
                }
                finally { window.Close(); }

                var savedTask = Assert.Single(SchedulerTaskSerializer.LoadFromFile(tasksFile));
                Assert.Equal(templateA.Value.FlowKey, Assert.IsType<FlowJobConfig>(savedTask.Config).FlowKey);
                templateA.Key = "已改名的巡检 A";

                var templateB = new TemplateModel<FlowParam>("当前 B", new FlowParam { Id = 711, FlowKey = "saved-flow-B" });
                fixture.CreateMainGraph(templateB);
                Assert.Same(templateB.Value, fixture.Manager.SelectedFlowParam);
                fixture.PreProcess.Release.SetResult(true);
                await scheduler.Start();
                await fixture.PostProcess.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(history.Reader.TryRead(out _));

                DateTime now = DateTime.UtcNow;
                fixture.PostProcess.Release.SetResult([new PostProcessExecutionResult("归档", "Fixture", PostProcessFailurePolicy.Required,
                    PostProcessExecutionStatus.ReturnedFalse, "归档失败", now, now)]);
                var record = await history.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(record.Success);
                Assert.Contains(templateA.Key, record.Message);
                Assert.DoesNotContain(templateB.Key, record.Message);
                Assert.Contains(Engine.Properties.Resources.BatchNumber, record.Message);
                Assert.Contains("归档失败", record.Message);

                fixture.CreateMainGraph(templateB);
                var duplicate = new TemplateModel<FlowParam>("同标识的巡检模板", new FlowParam
                {
                    Id = 712, FlowKey = templateA.Value.FlowKey, DataBase64 = templateA.Value.DataBase64
                });
                TemplateFlow.Params.Insert(0, duplicate);
                await scheduler.TriggerJob(new JobKey(savedTask.JobName, savedTask.GroupName));
                var ambiguous = await history.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(ambiguous.Success);
                Assert.Same(templateB.Value, fixture.Manager.SelectedFlowParam);
                Assert.Contains(templateA.Value.FlowKey!, ambiguous.Message);
                Assert.DoesNotContain(duplicate.Key, ambiguous.Message);
                Assert.DoesNotContain(templateA, FlowJobConfig.SavedTemplates);
                Assert.DoesNotContain(duplicate, FlowJobConfig.SavedTemplates);
                TemplateFlow.Params.Remove(duplicate);

                var preProcessManager = PreProcessManager.GetInstance();
                var invalidAction = new PreProcessAction(fixture.PreProcess)
                {
                    ActionName = "Fixture unreadable configuration",
                    IsEnabled = true,
                    HasInvalidConfiguration = true,
                };
                preProcessManager.Processes.Add(invalidAction);
                await scheduler.TriggerJob(new JobKey(savedTask.JobName, savedTask.GroupName));
                var rejected = await history.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(rejected.Success);
                string rejection = string.Format(EngineLocalization.Get("Flow_PreProcess_InvalidEnabledAction"), invalidAction.ActionName);
                Assert.Contains(rejection, rejected.Message);
                Assert.Equal(rejection, fixture.Manager.View.logTextBox.Text);
                preProcessManager.Processes.Remove(invalidAction);

                TemplateFlow.Params.Remove(templateA);
                fixture.CreateMainGraph(templateB);
                await scheduler.TriggerJob(new JobKey(savedTask.JobName, savedTask.GroupName));
                var missing = await history.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(missing.Success);
                Assert.Contains(EngineLocalization.Get("任务绑定的流程模板不可用，请编辑任务并重新选择。"), missing.Message);
                Assert.DoesNotContain(templateB.Key, missing.Message);
                Assert.Same(templateB.Value, fixture.Manager.SelectedFlowParam);
            }
            finally
            {
                fixture.PreProcess.Release.TrySetResult(true);
                fixture.PostProcess.Release.TrySetResult([]);
                await scheduler.Shutdown(waitForJobsToComplete: true);
                managerInstance.SetValue(null, previousManager);
                File.Delete(tasksFile);
                File.Delete(tasksFile + ".bak");
            }
        }

        static IEnumerable<ComboBox> FindCombos(DependencyObject root)
        {
            if (root is ComboBox combo)
                yield return combo;
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                foreach (var descendant in FindCombos(child))
                    yield return descendant;
        }
    }

    [Fact]
    public void SupersededExecutionSnapshotCannotRunReplacementCanvasEvenForSameTemplate()
    {
        WithFixture(fixture =>
        {
            var template = new TemplateModel<FlowParam>("Selected flow", new FlowParam { Id = 703, Name = "Selected flow" });
            fixture.CreateMainGraph(template);
            var workspace = (FlowTemplateWorkspaceController)typeof(FlowExecutionSession)
                .GetField("_templateWorkspace", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.MainSession)!;
            Task<FlowTemplateExecutionSnapshotResult> selected = workspace.WaitForExecutionSnapshotAsync();
            Assert.True(selected.IsCompleted);
            FlowTemplateExecutionSnapshot snapshot = Assert.IsType<FlowTemplateExecutionSnapshot>(selected.Result.Snapshot);

            // Re-adopting a replacement canvas invalidates the generation even when the template ID is unchanged.
            var (_, replacementSink) = fixture.CreateMainGraph(template);
            STNodeEditor editor = fixture.Manager.View.STNodeEditorMain;
            STNode[] nodes = editor.Nodes.Cast<STNode>().ToArray();
            Assert.False(workspace.IsCurrentExecutionSnapshot(snapshot));
            Task<FlowRunFinalizedData?> run = fixture.MainSession.RunFlowAsync(snapshot);
            fixture.Run = run;
            Assert.True(run.IsCompleted);
            var failure = Assert.Throws<FlowStartRejectedException>(() => run.GetAwaiter().GetResult());
            fixture.Run = null;
            Assert.Equal(fixture.Manager.View.logTextBox.Text, failure.Message);

            Assert.Equal(nodes, editor.Nodes.Cast<STNode>().ToArray());
            Assert.False(editor.IsModified);
            Assert.True(editor.EnableEdit);
            Assert.False(fixture.Manager.View.IsExecutionActive);
            Assert.False(fixture.PreProcess.Entered.Task.IsCompleted);
            Assert.False(replacementSink.Started.Task.IsCompleted);
            Assert.False(fixture.PostProcess.Entered.Task.IsCompleted);
            Assert.Equal(EngineLocalization.Get("流程模板正在切换，请稍后重试。"), fixture.Manager.View.logTextBox.Text);
        });
    }

    internal static void WithCopilotGraph(Action<FlowCopilotService, STNodeEditor> action)
        => WithFixture(fixture => action(fixture.Manager.Copilot, fixture.Manager.View.STNodeEditorMain));

    private static void WithFixture(Action<EditingFixture> action, Func<MySqlConnectedEndpoint?>? getBatchEndpoint = null)
    {
        WpfTestHost.Invoke(() =>
        {
            var previousConfig = ConfigService.Instance;
            object? previousHandler = ConfigHandlerInstance.GetValue(null);
            var previousTemplates = TemplateFlow.Params;
            var config = new ConfigHandler { IsAutoSave = false };
            var theme = new ResourceDictionary { Source = new Uri("/ColorVision.Themes;component/Themes/Theme.xaml", UriKind.Relative) };
            // Timed button telemetry also reads ConfigHandler's singleton directly.
            TestEnvironment.SetConfig(config);
            ConfigHandlerInstance.SetValue(null, config);
            TemplateFlow.Params = [];
            try
            {
                Application.Current.Resources.MergedDictionaries.Add(theme);
                Assert.False(MySqlSetting.IsConnect, "This fixture must not run against a connected result database.");
                using var fixture = new EditingFixture(getBatchEndpoint);
                action(fixture);
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(theme);
                ConfigHandlerInstance.SetValue(null, previousHandler);
                TestEnvironment.SetConfig(previousConfig);
                TemplateFlow.Params = previousTemplates;
            }
        });
    }

    private static void PumpUntil(Task task)
    {
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
    }

    private static void AssertExecutionControls(ViewFlow view, bool active, bool stopping, bool indeterminate,
        DispatcherPriority priority = DispatcherPriority.ContextIdle)
    {
        // Let bindings initialize at idle, but check transitions before the deferred command requery hides a gray frame.
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);

        Assert.Equal(active, view.IsExecutionActive);
        Assert.Equal(stopping, view.IsExecutionStopping);
        Assert.Equal(indeterminate, view.IsExecutionProgressIndeterminate);
        Assert.Equal(active ? Visibility.Collapsed : Visibility.Visible, view.RunButton.Visibility);
        Assert.Equal(!active, view.RunButton.IsEnabled);
        Assert.Equal(active ? Visibility.Visible : Visibility.Collapsed, view.StopButton.Visibility);
        Assert.Equal(active && !stopping, view.StopButton.IsEnabled);
        Assert.Equal(stopping ? Visibility.Visible : Visibility.Collapsed, view.StoppingText.Visibility);
        Assert.Equal(active ? Visibility.Visible : Visibility.Collapsed, view.ProgressBar1.Visibility);
        Assert.Equal(indeterminate, view.ProgressBar1.IsIndeterminate);
        Assert.False(string.IsNullOrWhiteSpace(view.StoppingText.Text));
    }

    private sealed class EditingFixture : IDisposable
    {
        private static readonly FieldInfo PreProcessInstance = typeof(PreProcessManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo SessionJournal = typeof(FlowExecutionSession).GetField("_journalCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private readonly object? previousPreProcess = PreProcessInstance.GetValue(null);
        private readonly FlowExecutionJournalCoordinator journalCoordinator = new(() => new FlowExecutionJournal());
        public FlowEngineManager Manager { get; } = new();
        public ViewFlow View { get; }
        public FlowExecutionSession Session { get; }
        public FlowExecutionSession MainSession { get; }
        public ControlledPreProcess PreProcess { get; } = new();
        public ControlledPostProcess PostProcess { get; } = new();
        public TestStartNode Start { get; } = new();
        public StartSinkNode Sink { get; } = new();
        public Task? Run { get; set; }

        public EditingFixture(Func<MySqlConnectedEndpoint?>? getBatchEndpoint = null)
        {
            // Supply a healthy in-memory action list without touching the user's configuration.
            var preProcessManager = (PreProcessManager)RuntimeHelpers.GetUninitializedObject(typeof(PreProcessManager));
            typeof(PreProcessManager).GetField("_isConfigurationAvailable", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(preProcessManager, true);
            typeof(PreProcessManager).GetField("<Processes>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(preProcessManager, new ObservableCollection<PreProcessAction> { new(PreProcess) { IsEnabled = true } });
            PreProcessInstance.SetValue(null, preProcessManager);
            View = new ViewFlow(Manager, isStandalone: true, getBatchEndpoint);
            View.FlowEngineControl.AttachNodeEditor(View.STNodeEditorMain);
            Session = (FlowExecutionSession)typeof(ViewFlow).GetField("_executionSession", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(View)!;
            MainSession = (FlowExecutionSession)typeof(ViewFlow).GetField("_executionSession", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Manager.View)!;
            // The shared coordinator may already belong to another fixture's configuration.
            SessionJournal.SetValue(Session, journalCoordinator);
            SessionJournal.SetValue(MainSession, journalCoordinator);
            typeof(FlowExecutionSession).GetField("_runFinalizer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Session, new FlowRunFinalizer(PostProcess,
                    getBatchEndpoint == null ? new NoPersistence() : new DefaultFlowRunFinalizationPersistence()));
            typeof(FlowExecutionSession).GetField("_runFinalizer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(MainSession, new FlowRunFinalizer(PostProcess, new NoPersistence()));
            Start.Create();
            Sink.Create();
            View.STNodeEditorMain.Nodes.Add(Start);
            View.STNodeEditorMain.Nodes.Add(Sink);
            Assert.Equal(ConnectionStatus.Connected, Start.Output.ConnectOption(Sink.Input));
        }

        public (TestStartNode Start, StartSinkNode Sink) CreateMainGraph(TemplateModel<FlowParam> template)
        {
            STNodeEditor editor = Manager.View.STNodeEditorMain;
            editor.Nodes.Clear();
            var start = new TestStartNode();
            var sink = new StartSinkNode();
            start.Create();
            sink.Create();
            editor.Nodes.Add(start);
            editor.Nodes.Add(sink);
            Assert.Equal(ConnectionStatus.Connected, start.Output.ConnectOption(sink.Input));
            MainSession.AdoptSavedCanvas(template);
            editor.MarkSaved();
            return (start, sink);
        }

        public CopilotFlowValidationSnapshot ValidateCopilotWithoutEditing(string revision)
        {
            var view = Manager.View;
            var editor = view.STNodeEditorMain;
            var nodes = editor.Nodes.Cast<STNode>().ToArray();
            byte[] canvas = editor.GetCanvasData();
            var active = editor.ActiveNode;
            var selected = nodes.Where(node => node.IsSelected).ToArray();
            var history = (editor.IsModified, editor.CanUndo, editor.CanRedo);
            string summary = view.logTextBox.Text;
            var context = CopilotLiveContextRegistry.Current;
            int publications = 0;
            void OnContextChanged(object? _, EventArgs __) => publications++;
            CopilotLiveContextRegistry.CurrentChanged += OnContextChanged;
            CopilotFlowValidationSnapshot result;
            try { result = Manager.Copilot.ValidateCopilotFlowGraph(revision); }
            finally { CopilotLiveContextRegistry.CurrentChanged -= OnContextChanged; }
            Assert.Equal(nodes, editor.Nodes.Cast<STNode>().ToArray());
            Assert.Equal(canvas, editor.GetCanvasData());
            Assert.Same(active, editor.ActiveNode);
            Assert.Equal(selected, editor.Nodes.Cast<STNode>().Where(node => node.IsSelected).ToArray());
            Assert.Equal(history, (editor.IsModified, editor.CanUndo, editor.CanRedo));
            Assert.Equal(summary, view.logTextBox.Text);
            Assert.Same(context, CopilotLiveContextRegistry.Current);
            Assert.Equal(0, publications);
            Assert.Equal(nodes.Length, result.NodeCount);
            Assert.Equal(editor.GetConnectionInfo().Length, result.ConnectionCount);
            Assert.Equal(view.IsExecutionActive, result.IsExecutionActive);
            Assert.Equal(!editor.EnableEdit, result.IsEditorReadOnly);
            return result;
        }

        public void AssertEditingBlocked()
        {
            STNodeEditor editor = View.STNodeEditorMain;
            Assert.False(editor.EnableEdit);
            Assert.True(editor.IsEnabled);
            Assert.True(View.EditorCanvas.IsEnabled);
            Assert.False(View.ClearCommand.CanExecute(null));
            Assert.False(View.NewFlowCommand.CanExecute(null));
            Assert.False(View.ImportFlowCommand.CanExecute(null));
            Assert.False(View.AutoAlignmentCommand.CanExecute(null));
            Assert.False(editor.CanUndo);
            Assert.False(editor.CanRedo);

            STNode[] nodes = editor.Nodes.Cast<STNode>().ToArray();
            View.Clear();
            View.NewFlowCommand.Execute(null);
            View.ImportFlow();
            View.AutoAlignment();
            View.DeleteFlow();
            editor.Undo();
            editor.Redo();
            Assert.Throws<InvalidOperationException>(() => View.LoadStandaloneFlowParam(new FlowParam(), false));
            Assert.Throws<InvalidOperationException>(() => View.LoadStandaloneFile("must-not-be-read.stn"));
            Assert.Equal(nodes, editor.Nodes.Cast<STNode>().ToArray());
            Assert.Equal(1, Start.Output.ConnectionCount);

            editor.SetActiveNode(Start);
            View.EditorCanvas.RefreshNodePropertyPanel();
            Assert.False(View.EditorCanvas.NodePropertyPanel.IsEnabled);
            Assert.True(View.EditorCanvas.DocumentationViewButton.IsEnabled);
            View.EditorCanvas.DocumentationViewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(View.EditorCanvas.NodePropertyPanel.IsEnabled);
            View.EditorCanvas.ConfigurationViewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(View.EditorCanvas.NodePropertyPanel.IsEnabled);
            editor.MoveCanvas(42, 35, false, CanvasMoveArgs.All);
            Assert.Equal(42, editor.CanvasOffsetX);
            Assert.Equal(35, editor.CanvasOffsetY);
        }

        public void Dispose()
        {
            Session.StopFlow();
            MainSession.StopFlow();
            PreProcess.Release.TrySetResult(false);
            PostProcess.Release.TrySetResult([]);
            if (Run != null) PumpUntil(Run);
            View.Dispose();
            Manager.View.Dispose();
            Manager.DisplayFlow.Dispose();
            Manager.FlowEngineControl.Dispose();
            DockViewManager.GetInstance().RemoveView(Manager.View);
            (Manager.Copilot.GetType().GetField("_copilotAgentExtensionRegistration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Manager.Copilot) as IDisposable)?.Dispose();
            journalCoordinator.Dispose();
            PreProcessInstance.SetValue(null, previousPreProcess);
        }
    }

    private sealed class ControlledPreProcess : IPreProcessor
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> PreProcess(PreProcessContext context)
        {
            Entered.TrySetResult(true);
            return Release.Task;
        }
    }

    private sealed class ControlledPostProcess : IFlowPostProcessExecutor
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<PostProcessExecutionResult>> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<PostProcessExecutionResult>> ExecuteAsync(MeasureBatchModel batch, string flowName, string? flowKey)
        {
            Entered.TrySetResult(true);
            return Release.Task;
        }
    }

    private sealed class NoPersistence : IFlowRunFinalizationPersistence
    {
        public void ApplyRequiredPostProcessFailure(MeasureBatchModel batch, IReadOnlyList<PostProcessExecutionResult> results) { }
        public void RecordFallbackRun(FlowRunFinalizationRequest request, FlowStatus status) { }
    }

    public sealed class DescriptorEditingNode : CVCommonNode
    {
        private int _value;
        public DescriptorEditingNode() : base("Descriptor editing test", "Descriptor test", "Descriptor test") { }

        [STNodeProperty("Value", "A value with distinct text and persistence encodings", DescriptorType = typeof(UnitsPropertyDescriptor))]
        public int Value
        {
            get => _value;
            set
            {
                _value = value;
                if (value == 13) throw new InvalidOperationException("The test setter rejected its new value");
                OnPropertyChanged();
            }
        }
    }

    public sealed class UnitsPropertyDescriptor : STNodePropertyDescriptor
    {
        protected override object GetValueFromString(string text) => text.StartsWith("units:", StringComparison.Ordinal)
            ? int.Parse(text[6..], CultureInfo.InvariantCulture) : throw new FormatException("Expected units:<integer>");
        protected override byte[] GetBytesFromValue() => BitConverter.GetBytes((int)PropertyInfo.GetValue(Node)!);
        protected override object GetValueFromBytes(byte[] data) => BitConverter.ToInt32(data, 0);
    }

    private sealed class TestStartNode : BaseStartNode
    {
        public TestStartNode() : base("Editing test start") => NodeName = "Editing test start";
        public STNodeOption Output => m_op_start;
        public void Complete(CVStartCFC action)
        {
            action.FlowStatus = FlowStatus.Completed;
            Assert.True(action.TryFinish());
        }
    }

    private sealed class StartSinkNode : STNode
    {
        public STNodeOption Input { get; private set; } = null!;
        public TaskCompletionSource<CVStartCFC> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            Input.DataTransfer += (_, e) =>
            {
                if (e.TargetOption.Data is CVStartCFC action && action.IsRunning) Started.TrySetResult(action);
            };
        }
    }
}
