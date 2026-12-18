using ColorVision.Engine;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using SqlSugar;
using ST.Library.UI.NodeEditor;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows.Threading;

namespace ProjectARVRPro.Tests;

[Collection(nameof(SocketControlTestGroup))]
public sealed class FlowBatchFinalizationTests
{
    // Hold the End node until the test chooses whether completion or stop wins.
    private sealed class WaitingNode : CVEndNode
    {
        protected override void DoNodeEnded(CVStartCFC startAction) { }
        public void Complete(CVStartCFC action) => base.DoNodeEnded(action);
    }

    [Theory]
    [InlineData(FlowStatus.Completed)]
    [InlineData(FlowStatus.Canceled)]
    [InlineData(FlowStatus.OverTime)]
    public Task StopAndCloseKeepTheRunOutcomeAndStationMessage(FlowStatus expected) =>
        ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
        {
            using var editor = new STNodeEditor();
            using var engine = new FlowEngineControl(editor, false, new FlowNodeManager()) { PersistResults = false };
            var (start, waiting) = CreateWaitingFlow(editor);

            var receipt = new ArvrFlowBatchReceipt(new MeasureBatchModel { Id = 3, Code = "current" }, () => throw new InvalidOperationException());
            var watchdog = TimeSpan.FromSeconds(5);
            var run = await receipt.StartAsync(engine, expected == FlowStatus.OverTime ? TimeSpan.FromMilliseconds(40) : null);
            Assert.True(run.Started);
            if (expected == FlowStatus.Completed)
            {
                var action = Assert.IsType<CVStartCFC>(start.GetCFC(receipt.Code));
                using var deferred = action.DeferFlowCompletionNotification();
                waiting.Complete(action);
                Assert.True(action.HasFinished);
                receipt.RequestUserStop();
            }
            else if (expected == FlowStatus.Canceled)
            {
                receipt.RequestUserStop();
            }
            else
            {
                await run.Completion.WaitAsync(watchdog);
            }

            var closed = await receipt.StopAsync().WaitAsync(watchdog);
            var outcome = await receipt.AwaitCompletionAsync(run).WaitAsync(watchdog);
            Assert.Equal(expected, closed?.Status);
            Assert.Equal(expected, outcome.Status);
            Assert.Equal(expected == FlowStatus.Completed, outcome.Succeeded);
            Assert.Equal(outcome, closed);
            var terminal = await run.Completion;
            Assert.Equal(terminal.ExecutionId, outcome.ExecutionId);
            if (expected == FlowStatus.Canceled)
                Assert.Equal("用户停止测试", outcome.Message);
            else
                Assert.Same(terminal, outcome);
            if (expected == FlowStatus.OverTime)
            {
                Assert.True(outcome.IsExecutionTimeout);
                Assert.Equal("MTF(Camera) OverTime 10min", ARVRWindow.GetRunAllMessage(outcome, true, "MTF", "Camera"));
                var nodeTimeout = new FlowRunResult("start", receipt.Code, FlowStatus.OverTime, 0, "node-specific timeout");
                Assert.Equal(nodeTimeout.Message, ARVRWindow.GetRunAllMessage(nodeTimeout, true, "MTF", "Camera"));
            }
        });

    private static (CameraOverrideTestStartNode Start, WaitingNode End) CreateWaitingFlow(STNodeEditor editor)
    {
        var start = new CameraOverrideTestStartNode();
        var waiting = new WaitingNode();
        start.Create();
        waiting.Create();
        editor.Nodes.Add(start);
        editor.Nodes.Add(waiting);
        var output = start.GetAllOutputOptions().First(option => option.DataType == typeof(CVStartCFC));
        Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(waiting.m_in_start));
        return (start, waiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DirectExecutionAndStationCannotTakeEachOthersReservation(bool runAll) =>
        SocketControlTests.WithSocketWindowAsync(async (window, _, _) =>
        {
            using var editor = new STNodeEditor();
            using var engine = new FlowEngineControl(editor, false, new FlowNodeManager()) { PersistResults = false };
            CreateWaitingFlow(editor);
            const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(ARVRWindow).GetField("flowEngine", fields)!.SetValue(window, engine);
            engine.CanStartFromCommand = window.CanStartFromCommand;
            var watchdog = TimeSpan.FromSeconds(5);

            var external = await engine.StartAsync(engine.GetStartNodeName(), "external");
            Assert.True(external.Started);
            Assert.False(window.TryReserveFlowStart(runAll));
            Assert.False(external.Completion.IsCompleted);
            var stop = Assert.IsType<Action>(window.CaptureTestStop());
            stop();
            Assert.Equal(FlowStatus.Canceled, (await external.Completion.WaitAsync(watchdog)).Status);
            Assert.Null(window.CaptureTestStop());
            Assert.True(await Task.Run(engine.CanStartFromCommand));

            var retry = await engine.StartAsync(engine.GetStartNodeName(), "external");
            Assert.True(retry.Started);
            stop();
            Assert.False(engine.IsStopping);
            Assert.True(engine.IsRunning);
            Assert.False(retry.Completion.IsCompleted);
            Assert.IsType<Action>(window.CaptureTestStop())();
            Assert.Equal(FlowStatus.Canceled, (await retry.Completion.WaitAsync(watchdog)).Status);

            Assert.True(window.TryReserveFlowStart(runAll));
            Assert.False(await Task.Run(engine.CanStartFromCommand));
            Assert.False(window.TryReserveFlowStart(!runAll));
            var receipt = new ArvrFlowBatchReceipt(new MeasureBatchModel { Id = 3, Code = "station" }, () => throw new InvalidOperationException());
            var run = await receipt.StartAsync(engine);
            Assert.True(run.Started);
            Assert.Null(window.CaptureTestStop()); // still preparing a single run or executing RunAll
            stop(); // A queued click for the previous graph cannot stop the station run.
            receipt.RequestUserStop();
            Assert.Equal(FlowStatus.Canceled, (await run.Completion.WaitAsync(watchdog)).Status);
            Assert.False(await Task.Run(engine.CanStartFromCommand));
        });

    [Fact]
    public Task StoppingAFinishedBatchCannotCancelANewerRunWithTheSameCode() =>
        ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
        {
            using var editor = new STNodeEditor();
            using var engine = new FlowEngineControl(editor, false, new FlowNodeManager()) { PersistResults = false };
            var (start, waiting) = CreateWaitingFlow(editor);
            var watchdog = TimeSpan.FromSeconds(5);
            var first = new ArvrFlowBatchReceipt(new MeasureBatchModel { Id = 1, Code = "shared" }, () => throw new InvalidOperationException());
            var next = new ArvrFlowBatchReceipt(new MeasureBatchModel { Id = 2, Code = first.Code }, () => throw new InvalidOperationException());
            var firstRun = await first.StartAsync(engine);
            Assert.True(firstRun.Started);
            waiting.Complete(Assert.IsType<CVStartCFC>(start.GetCFC(first.Code)));
            var firstResult = await firstRun.Completion.WaitAsync(watchdog);

            var nextRun = await next.StartAsync(engine);
            Assert.True(nextRun.Started);
            first.RequestUserStop();
            Assert.Same(firstResult, await first.StopAsync().WaitAsync(watchdog));
            Assert.True(engine.IsRunning);
            Assert.False(nextRun.Completion.IsCompleted);

            waiting.Complete(Assert.IsType<CVStartCFC>(start.GetCFC(next.Code)));
            var nextResult = await nextRun.Completion.WaitAsync(watchdog);
            Assert.Equal(FlowStatus.Completed, firstResult.Status);
            Assert.Equal(FlowStatus.Completed, nextResult.Status);
            Assert.NotEqual(firstResult.ExecutionId, nextResult.ExecutionId);
        });

    [Fact]
    public Task ImmediateCompletionYieldsUntilAcceptanceAndRejectsAnotherBatch() =>
        ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
        {
            var receipt = new ArvrFlowBatchReceipt(new MeasureBatchModel { Id = 1, Code = "current" }, () => throw new InvalidOperationException());
            var terminal = new FlowRunResult("start", receipt.Code, FlowStatus.Completed, 36, "OK");
            var run = new FlowEngineRun(true, Task.FromResult(terminal));
            Task<FlowRunResult> completed = receipt.AwaitCompletionAsync(run);
            Assert.False(completed.IsCompleted);
            FlowRunResult outcome = await completed;
            Assert.Same(terminal, outcome);
            Assert.Equal((receipt.Code, FlowStatus.Completed, 36L), (outcome.SerialNumber, outcome.Status, outcome.TotalTime));

            var previous = new FlowRunResult("start", "previous", FlowStatus.Failed, 72, "previous outcome");
            await Assert.ThrowsAsync<InvalidOperationException>(() => receipt.AwaitCompletionAsync(new FlowEngineRun(true, Task.FromResult(previous))));
        });

    [Fact]
    public Task CanceledBeforeDispatchReturnsOneCanceledOutcomeAndCannotReuseTheBatch() =>
        ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
        {
            using var editor = new STNodeEditor();
            using var engine = new FlowEngineControl(editor, false);
            var receipt = new ArvrFlowBatchReceipt(new MeasureBatchModel { Id = 2, Code = "cancel" }, () => throw new InvalidOperationException());
            FlowEngineRun run = await receipt.StartAsync(engine, cancellationToken: new CancellationToken(canceled: true));
            Assert.False(run.Started);
            Assert.False(engine.IsRunning);
            FlowRunResult outcome = await receipt.AwaitCompletionAsync(run);
            Assert.Equal((receipt.Code, FlowStatus.Canceled), (outcome.SerialNumber, outcome.Status));
            Assert.Equal(FlowStatus.Canceled, (await receipt.StopAsync())?.Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() => receipt.StartAsync(engine));
        });

    [Fact]
    public async Task DeferredBatchOutcomeUsesTheOriginalDatabaseAndPreservesArchiveStatus()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ARVR-batch-database-");
        try
        {
            ConnectionConfig original = Database("original.db");
            ConnectionConfig replacement = Database("replacement.db");
            int id = Seed(original, "original");
            Assert.Equal(id, Seed(replacement, "replacement"));
            var batch = new MeasureBatchModel { Id = id, Code = "original", FlowStatus = FlowStatus.Completed, TotalTime = 75, Result = "original outcome" };
            var receipt = new ArvrFlowBatchReceipt(batch, () => new SqlSugarClient(original));
            var finalization = new FlowBatchFinalization();
            await finalization.RunAsync(receipt.WriteOutcome);

            MeasureBatchModel updated = Read(original, id);
            Assert.Equal(("original", "original outcome", FlowStatus.Completed, ArchiveStatus.Archived, 75),
                (updated.Code, updated.Result, updated.FlowStatus, updated.ArchiveStatus, updated.TotalTime));
            MeasureBatchModel untouched = Read(replacement, id);
            Assert.Equal(("replacement", "replacement", FlowStatus.Ready), (untouched.Code, untouched.Result, untouched.FlowStatus));

            var mismatchedReceipt = new ArvrFlowBatchReceipt(batch, () => new SqlSugarClient(replacement));
            await Assert.ThrowsAsync<InvalidOperationException>(() => finalization.RunAsync(mismatchedReceipt.WriteOutcome));
            untouched = Read(replacement, id);
            Assert.Equal(("replacement", "replacement", FlowStatus.Ready), (untouched.Code, untouched.Result, untouched.FlowStatus));

            ConnectionConfig Database(string name) => new()
            {
                DbType = DbType.Sqlite,
                ConnectionString = $"Data Source={Path.Combine(directory.FullName, name)};Pooling=False",
                InitKeyType = InitKeyType.Attribute,
                IsAutoCloseConnection = true,
            };
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }

        static int Seed(ConnectionConfig connection, string code)
        {
            using var db = new SqlSugarClient(connection);
            db.CodeFirst.InitTables<MeasureBatchModel>();
            return db.Insertable(new MeasureBatchModel { Code = code, Result = code, ArchiveStatus = ArchiveStatus.Archived }).ExecuteReturnIdentity();
        }

        static MeasureBatchModel Read(ConnectionConfig connection, int id)
        {
            using var db = new SqlSugarClient(connection);
            return Assert.IsType<MeasureBatchModel>(db.Queryable<MeasureBatchModel>().First(batch => batch.Id == id));
        }
    }

    [Fact]
    public Task DispatcherCanRespondAndDrainThePendingWriteBeforeResumingFinalization() =>
        ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
        {
            var finalization = new FlowBatchFinalization();
            finalization.BeginCompletion();
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim release = new();
            TimeSpan watchdog = TimeSpan.FromSeconds(10);
            int writes = 0;
            Task completed = finalization.RunAsync(() =>
            {
                Interlocked.Increment(ref writes);
                entered.SetResult();
                Assert.True(release.Wait(watchdog));
            });

            try
            {
                await entered.Task.WaitAsync(watchdog);
                Assert.False(completed.IsCompleted);
                Task pending = Assert.IsAssignableFrom<Task>(finalization.PendingWrite);
                bool dispatcherResponded = await Dispatcher.CurrentDispatcher.InvokeAsync(() => true);
                Assert.True(dispatcherResponded);
                await Assert.ThrowsAsync<InvalidOperationException>(() => finalization.RunAsync(() => Interlocked.Increment(ref writes)));

                CancelEventArgs intercepted = new() { Cancel = true };
                finalization.OnClosing(intercepted);
                Assert.False(finalization.CloseRequested);

                CancelEventArgs close = new();
                finalization.OnClosing(close);
                Assert.True(close.Cancel);
                Assert.True(finalization.CloseRequested);

                release.Set();
                // Closing on the dispatcher waits for the command, even though the
                // finalization continuation cannot run until the close handler returns.
                pending.WaitAsync(watchdog).GetAwaiter().GetResult();
                Assert.False(completed.IsCompleted);
            }
            finally
            {
                release.Set();
                await completed;
            }

            Assert.Equal(1, writes);
            Assert.Null(finalization.PendingWrite);
            Assert.True(finalization.IsCompleting);
            CancelEventArgs repeatedClose = new();
            finalization.OnClosing(repeatedClose);
            Assert.True(repeatedClose.Cancel);
            Assert.True(finalization.EndCompletion());
            Assert.False(finalization.EndCompletion());

            CancelEventArgs replay = new();
            finalization.OnClosing(replay);
            Assert.False(replay.Cancel);
            Assert.False(finalization.CloseRequested);
        });

    [Fact]
    public Task FailedWriteLeavesTheCompletionGuardInPlaceUntilResultCleanupEnds() =>
        ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
        {
            var finalization = new FlowBatchFinalization();
            finalization.BeginCompletion();
            var failure = new InvalidOperationException("Database write failed.");

            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                () => finalization.RunAsync(() => throw failure)));
            Assert.Null(finalization.PendingWrite);
            Assert.True(finalization.IsCompleting);
            Assert.False(finalization.EndCompletion());
            Assert.False(finalization.IsCompleting);

            int nextBatchWrites = 0;
            finalization.BeginCompletion();
            await finalization.RunAsync(() => Interlocked.Increment(ref nextBatchWrites));
            Assert.Equal(1, nextBatchWrites);
            Assert.Null(finalization.PendingWrite);
            Assert.False(finalization.EndCompletion());
        });
}
