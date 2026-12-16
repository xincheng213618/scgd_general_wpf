#pragma warning disable CA1707
using ColorVision.Engine.FlowProcessing;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;

namespace ColorVision.UI.Tests;

public class FlowEngineExecutionTests
{
    [Theory]
    [InlineData(FlowStatus.Completed)]
    [InlineData(FlowStatus.Failed)]
    [InlineData(FlowStatus.Canceled)]
    [InlineData(FlowStatus.OverTime)]
    public void NodeAndEngineKeepTheSameTerminalResultDespiteLateChanges(FlowStatus status)
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            const string sn = "SN-Finished";
            Assert.DoesNotContain(typeof(FlowRunResult).GetProperties(), property =>
                property.SetMethod is { IsPublic: true } setter &&
                !setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)));
            var execution = fixture.RunAsync("Selected", sn, executionTimeout: null);
            var action = Assert.IsType<CVStartCFC>(start.GetCFC(sn));
            bool hasError = status is FlowStatus.Failed or FlowStatus.OverTime;
            using (action.DeferFlowCompletionNotification())
            {
                if (hasError)
                {
                    action.Data["ErrorNodeName"] = "Sensor";
                    action.Data["ErrorNodeId"] = "node-1";
                    action.Data["Msg"] = "read failed";
                }
                start.Complete(sn, status);
                action.FlowStatus = FlowStatus.Paused;
                action.Data["Msg"] = "late change";
                Assert.False(action.TryFinish());
                Assert.Equal(status, action.TerminalResult.Status);
                Assert.False(action.Completion.IsCompleted);
                Assert.False(execution.IsCompleted);
            }

            var result = execution.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.True(result.Started);
            Assert.Same(action.TerminalResult, result.Data);
            Assert.True(action.Completion.IsCompletedSuccessfully);
            Assert.Same(action.Completion.GetAwaiter().GetResult(), result.Data);
            Assert.Equal(status, result.Data.Status);
            Assert.False(result.Data.IsExecutionTimeout);
            Assert.Equal(hasError ? "read failed" : status == FlowStatus.Canceled ? "Flow execution was canceled." : string.Empty, result.Data.Message);
            Assert.Equal(hasError ? "Sensor" : string.Empty, result.Data.ErrorNodeName);
            Assert.Equal(hasError ? "node-1" : string.Empty, result.Data.ErrorNodeId);
            Assert.Equal(action.RuntimeResources.ExecutionId, result.Data.ExecutionId);
            Assert.Equal((long)action.GetTotalTime().TotalMilliseconds, result.Data.TotalTime);
        });
    }

    [Theory]
    [InlineData("SN-Completed", "SN-Completed")]
    [InlineData("SN?Completed", "SN_Completed")]
    public void EngineCompletionReturnsTheMatchingResult(string requestedSerialNumber, string executionSerialNumber)
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");

            var execution = fixture.RunAsync(
                "Selected",
                requestedSerialNumber,
                executionTimeout: null);
            Assert.False(execution.IsCompleted);

            Assert.Equal(executionSerialNumber, start.GetCFC(executionSerialNumber).SerialNumber);
            start.Complete(executionSerialNumber, FlowStatus.Completed);
            var result = execution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.True(result.Started);
            Assert.Equal(FlowStatus.Completed, result.Data.Status);
            Assert.Equal("Selected", result.Data.StartNodeName);
            Assert.Equal(executionSerialNumber, result.Data.SerialNumber);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void FlowCanCompleteSynchronouslyDuringTheFirstDispatch()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            fixture.Engine.PersistResults = false;
            TestStartNode start = fixture.AddStart("Selected");
            StartSinkNode sink = fixture.Connect(start);
            sink.Input.DataTransfer += (_, e) =>
            {
                if (e.TargetOption.Data is CVStartCFC action && action.IsRunning)
                    start.Complete(action.SerialNumber, FlowStatus.Completed);
            };

            var result = fixture.RunAsync("Selected", "SN-Inline", executionTimeout: null)
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

            Assert.True(result.Started);
            Assert.Equal(FlowStatus.Completed, result.Data.Status);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void CompletionDuringReadinessCannotCompleteTheNextRunWithTheSameSerialNumber()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            const string serialNumber = "SN-Reused-During-Readiness";
            var first = fixture.RunAsync("Selected", serialNumber);
            CVStartCFC previousRun = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
            using var deferred = previousRun.DeferFlowCompletionNotification();
            start.Complete(serialNumber, FlowStatus.Completed);
            fixture.Engine.Stop();
            var firstResult = first.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.True(firstResult.Started);
            Assert.Equal(FlowStatus.Completed, firstResult.Data.Status);
            Assert.Same(previousRun.TerminalResult, firstResult.Data);
            Assert.False(previousRun.Completion.IsCompleted);
            start.RequiresReady = true;
            start.Ready = false;
            start.EnsureReadyHandler = _ =>
            {
                deferred.Dispose();
                start.Ready = true;
                return Task.FromResult(true);
            };

            var retry = fixture.RunAsync("Selected", serialNumber, executionTimeout: null);

            var nextRun = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
            Assert.NotSame(previousRun, nextRun);
            Assert.True(previousRun.Completion.IsCompletedSuccessfully);
            Assert.Same(firstResult.Data, previousRun.Completion.GetAwaiter().GetResult());
            Assert.False(retry.IsCompleted);
            start.Complete(serialNumber, FlowStatus.Completed);
            var result = retry.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(FlowStatus.Completed, result.Data.Status);
            Assert.Same(nextRun.TerminalResult, result.Data);
            Assert.NotEqual(firstResult.Data.ExecutionId, result.Data.ExecutionId);
        });
    }

    [Fact]
    public void StopAllowsRestartWhenTheIdleNotificationIsPublished()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            const string serialNumber = "SN-Reused-After-Stop";
            FlowEngineRun first = fixture.Engine.StartAsync("Selected", serialNumber).GetAwaiter().GetResult();
            Assert.True(first.Started);
            CVStartCFC previousRun = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
            Task<FlowEngineRun>? retry = null;
            void RestartOnIdle(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(FlowEngineControl.IsRunning) && !fixture.Engine.IsRunning)
                    retry = fixture.Engine.StartAsync("Selected", serialNumber);
            }

            fixture.Engine.PropertyChanged += RestartOnIdle;
            try
            {
                fixture.Engine.Stop();
                Assert.Equal(FlowStatus.Canceled, first.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            }
            finally { fixture.Engine.PropertyChanged -= RestartOnIdle; }

            Assert.NotNull(retry);
            Assert.True(retry.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Started);
            Assert.NotSame(previousRun, Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber)));
            Assert.True(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void CompletedEngineResultSurvivesStopBeforeTheUiNotification()
    {
        WpfTestHost.Invoke(() =>
        {
            using var fixture = new FlowFixture();
            using var cancellation = new CancellationTokenSource();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            const string serialNumber = "SN-Terminal-Before-Stop";
            FlowEngineRun execution = fixture.Engine.StartAsync("Selected", serialNumber, cancellationToken: cancellation.Token).GetAwaiter().GetResult();
            Assert.True(execution.Started);
            var action = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
            using var deferred = action.DeferFlowCompletionNotification();
            // The dispatcher remains occupied until the worker has committed the result.
            Task.Run(() => start.Complete(serialNumber, FlowStatus.Failed))
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.False(execution.Completion.IsCompleted);
            Assert.Equal(FlowStatus.Failed, action.TerminalResult.Status);
            fixture.Engine.Stop();
            cancellation.Cancel();
            var result = execution.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(FlowStatus.Failed, result.Status);
            Assert.Same(action.TerminalResult, result);
            Assert.Equal(action.RuntimeResources.ExecutionId, result.ExecutionId);
            Assert.False(action.Completion.IsCompleted);
            deferred.Dispose();
            Assert.Same(result, action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void CancellationAfterReadinessButBeforeStartDoesNotStartTheFlow()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            using var cancellation = new CancellationTokenSource();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            start.RequiresReady = true;
            start.EnsureReadyHandler = _ =>
            {
                start.Ready = true;
                cancellation.Cancel();
                return Task.FromResult(true);
            };

            var result = fixture.RunAsync(
                    "Selected",
                    "SN-Canceled-Before-Start",
                    executionTimeout: null,
                    cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.False(result.Started);
            Assert.Equal(FlowStatus.Canceled, result.Data.Status);
            Assert.False(start.Running);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void StopDuringFinalStartCheckDoesNotDispatchTheFirstNode()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddStart("Selected");
            var sink = fixture.Connect(start);
            int dispatched = 0;
            sink.Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is CVStartCFC { IsRunning: true }) dispatched++;
            };

            var run = fixture.Engine.StartAsync(start.NodeName, "stop-before-dispatch",
                initializeRuntimeResources: _ => fixture.Engine.Stop()).GetAwaiter().GetResult();

            Assert.False(run.Started);
            Assert.Equal(FlowStatus.Canceled, run.Completion.GetAwaiter().GetResult().Status);
            Assert.Equal(0, dispatched);
            Assert.False(start.Running);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void CancellationStopsTheSelectedStartNode()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode first = fixture.AddConnectedStart("First");
            TestStartNode selected = fixture.AddConnectedStart("Selected");
            using var cancellation = new CancellationTokenSource();

            var execution = fixture.RunAsync(
                "Selected",
                "SN-Canceled",
                executionTimeout: null,
                cancellation.Token);
            var active = Assert.IsType<CVStartCFC>(selected.GetCFC("SN-Canceled"));
            Assert.False(first.Running);

            cancellation.Cancel();
            var result = execution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.True(result.Started);
            Assert.Equal(FlowStatus.Canceled, result.Data.Status);
            Assert.Same(active.TerminalResult, result.Data);
            Assert.False(selected.Running);
            Assert.False(first.Running);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void StopDuringReadinessReleasesTheEngineEvenIfTheNodeIgnoresCancellation()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddConnectedStart("Selected");
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            start.RequiresReady = true;
            start.Ready = false;
            start.EnsureReadyHandler = _ => ready.Task;
            var waiting = fixture.Engine.StartAsync(start.NodeName, "same");
            Assert.False(waiting.IsCompleted);
            Assert.True(fixture.Engine.IsRunning);
            Assert.False(fixture.Engine.StartAsync(start.NodeName, "same").GetAwaiter().GetResult().Started);
            fixture.Engine.Stop();
            var canceled = waiting.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.False(canceled.Started);
            Assert.Equal(FlowStatus.Canceled, canceled.Completion.GetAwaiter().GetResult().Status);
            Assert.False(fixture.Engine.IsRunning);
            Assert.False(start.Running);

            start.RequiresReady = false;
            var next = fixture.Engine.StartAsync(start.NodeName, "same").GetAwaiter().GetResult();
            Assert.True(next.Started);
            ready.SetResult(true);
            Assert.False(next.Completion.IsCompleted);
            start.Complete("same", FlowStatus.Completed);
            Assert.Equal(FlowStatus.Completed, next.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
        });
    }

    [Fact]
    public void CommandStartCannotBypassReadinessExecutionOrDeferredCompletionOnAnotherStart()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var selected = fixture.AddConnectedStart("Selected");
            var other = fixture.AddStart("Other");
            int otherDispatches = 0;
            fixture.Connect(other).Input.DataTransfer += (_, e) =>
            {
                if (e.Data is CVStartCFC { IsRunning: true })
                    Interlocked.Increment(ref otherDispatches);
            };

            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            selected.RequiresReady = true;
            selected.EnsureReadyHandler = _ => ready.Task;
            var request = fixture.Engine.StartAsync(selected.NodeName, "SN-Owner");

            void AssertCommandBlocked()
            {
                Assert.True(fixture.Engine.IsRunning);
                other.DispatchCommand(ActionTypeEnum.Start, "SN-Other");
                Assert.False(other.Running);
                Assert.Equal(0, Volatile.Read(ref otherDispatches));
            }

            Assert.False(request.IsCompleted);
            Assert.False(selected.Running);
            AssertCommandBlocked();

            selected.Ready = true;
            ready.SetResult(true);
            var run = request.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.True(run.Started);
            var action = Assert.IsType<CVStartCFC>(selected.GetCFC("SN-Owner"));
            AssertCommandBlocked();

            using (action.DeferFlowCompletionNotification())
            {
                Assert.True(action.TryFinish());
                Assert.False(selected.Running);
                Assert.False(run.Completion.IsCompleted);
                AssertCommandBlocked();
            }

            Assert.Equal(FlowStatus.Completed, run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            other.DispatchCommand(ActionTypeEnum.Start, "SN-Other");
            Assert.Equal(1, Volatile.Read(ref otherDispatches));
            var restarted = Assert.IsType<CVStartCFC>(other.GetCFC("SN-Other"));
            var idle = fixture.NextRunningNotification(false);
            Assert.True(restarted.TryFinish());
            idle.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        });
    }

    [Fact]
    public void DetachedNodesIgnoreLateStartCommands()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddConnectedStart("Selected");
            fixture.Engine.DetachNodeEditor();
            start.DispatchCommand(ActionTypeEnum.Start, "SN-Late");
            Assert.False(start.Running);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void CommandStartNotifiesTheEngineRejectsACompetingRunAndCanBeStoppedByTheController()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var selected = fixture.AddConnectedStart("Selected");
            var other = fixture.AddConnectedStart("Other");
            var running = fixture.NextRunningNotification(true);
            var idle = fixture.NextRunningNotification(false);

            other.DispatchCommand(ActionTypeEnum.Start, "SN-Command");
            var action = Assert.IsType<CVStartCFC>(other.GetCFC("SN-Command"));
            running.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.True(fixture.Engine.IsRunning);

            var rejected = fixture.Engine.StartAsync(selected.NodeName, "SN-Controller").GetAwaiter().GetResult();
            Assert.False(rejected.Started);
            Assert.Equal(FlowStatus.Failed, rejected.Completion.GetAwaiter().GetResult().Status);
            Assert.False(selected.Running);
            Assert.False(idle.IsCompleted);
            Assert.False(action.Completion.IsCompleted);

            fixture.Engine.Stop();
            var result = action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            idle.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(FlowStatus.Canceled, result.Status);
            Assert.Equal(action.RuntimeResources.ExecutionId, result.ExecutionId);
            Assert.True(action.RuntimeResources.IsDisposed);
            Assert.False(fixture.Engine.IsRunning);

            var retry = fixture.Engine.StartAsync(selected.NodeName, "SN-Controller").GetAwaiter().GetResult();
            Assert.True(retry.Started);
            selected.Complete("SN-Controller", FlowStatus.Completed);
            Assert.Equal(FlowStatus.Completed, retry.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommandWaitingForReadinessOwnsTheEngineUntilMatchingStopOrControllerStop(bool commandStop)
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddConnectedStart("Command");
            var other = fixture.AddConnectedStart("Other");
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            start.RequiresReady = true;
            start.EnsureReadyHandler = token =>
            {
                waiting.TrySetResult(token);
                return ready.Task;
            };

            var idle = fixture.NextRunningNotification(false);
            start.DispatchCommand(ActionTypeEnum.Start, "SN?1");
            var readinessToken = waiting.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.True(fixture.Engine.IsRunning);
            Assert.False(start.Running);
            Assert.False(fixture.Engine.StartAsync(other.NodeName, "SN_1").GetAwaiter().GetResult().Started);
            other.DispatchCommand(ActionTypeEnum.Stop, "SN_1");
            start.DispatchCommand(ActionTypeEnum.Stop, "wrong");
            Assert.False(readinessToken.IsCancellationRequested);
            Assert.False(idle.IsCompleted);

            if (commandStop)
                start.DispatchCommand(ActionTypeEnum.Stop, "SN_1");
            else
                fixture.Engine.Stop();

            idle.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.True(readinessToken.IsCancellationRequested);
            Assert.False(fixture.Engine.IsRunning);
            var next = fixture.Engine.StartAsync(other.NodeName, "SN_1").GetAwaiter().GetResult();
            Assert.True(next.Started);
            start.Ready = true;
            ready.SetResult(true);
            Assert.False(start.Running);
            Assert.False(next.Completion.IsCompleted);
            other.Complete("SN_1", FlowStatus.Completed);
            Assert.Equal(FlowStatus.Completed, next.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
        });
    }

    [Fact]
    public void DisablingCommandStartsAllowsControllerStartsAndDoesNotPreventStoppingAnActiveRun()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddConnectedStart("Selected");
            bool allowed = false;
            fixture.Engine.CanStartFromCommand = () => allowed;
            start.DispatchCommand(ActionTypeEnum.Start, "SN-Gated");
            Assert.False(start.Running);
            Assert.False(fixture.Engine.IsRunning);

            var normal = fixture.Engine.StartAsync(start.NodeName, "SN-Gated").GetAwaiter().GetResult();
            Assert.True(normal.Started);
            start.DispatchCommand(ActionTypeEnum.Stop, "SN-Gated");
            Assert.Equal(FlowStatus.Canceled, normal.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);

            allowed = true;
            start.DispatchCommand(ActionTypeEnum.Start, "SN-Gated");
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("SN-Gated"));
            allowed = false;
            var idle = fixture.NextRunningNotification(false);
            start.DispatchCommand(ActionTypeEnum.Stop, "SN-Gated");
            Assert.Equal(FlowStatus.Canceled, action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            idle.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void CommandsOnlyPauseResumeAndStopTheMatchingControllerRun()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddStart("Selected");
            var transfers = new System.Collections.Concurrent.ConcurrentQueue<FlowStatus>();
            fixture.Connect(start).Input.DataTransfer += (_, e) =>
            {
                if (e.Data is CVStartCFC current)
                    transfers.Enqueue(current.FlowStatus);
            };
            const string serial = "SN?1";
            const string normalized = "SN_1";
            var run = fixture.Engine.StartAsync(start.NodeName, serial).GetAwaiter().GetResult();
            Assert.True(run.Started);
            var action = Assert.IsType<CVStartCFC>(start.GetCFC(normalized));

            start.DispatchCommand(ActionTypeEnum.Pause, "wrong");
            start.DispatchCommand(ActionTypeEnum.Stop, "wrong");
            Assert.True(action.IsRunning);
            start.DispatchCommand(ActionTypeEnum.Pause, normalized);
            Assert.True(action.IsPaused);
            start.DispatchCommand(ActionTypeEnum.Start, "wrong");
            Assert.True(action.IsPaused);
            Assert.True(fixture.Engine.IsRunning);
            Assert.False(run.Completion.IsCompleted);

            start.DispatchCommand(ActionTypeEnum.Start, serial);
            Assert.True(action.IsRunning);
            Assert.Same(action, start.GetCFC(normalized));
            start.DispatchCommand(ActionTypeEnum.Stop, normalized);

            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(FlowStatus.Canceled, result.Status);
            Assert.Same(action.TerminalResult, result);
            Assert.Equal(new[] { FlowStatus.Runing, FlowStatus.Paused, FlowStatus.Runing, FlowStatus.Canceled }, transfers);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StopDuringFirstDispatchSettlesTheSameActionBeforeTheNodeReturns(bool useToken)
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            using var cancellation = new CancellationTokenSource();
            var start = fixture.AddStart("Selected");
            var sink = fixture.Connect(start);
            FlowRunResult? whileDispatching = null;
            bool? lateFinish = null;
            sink.Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is not CVStartCFC { IsRunning: true } action) return;
                if (useToken) cancellation.Cancel();
                else fixture.Engine.Stop();
                whileDispatching = action.TerminalResult;
                lateFinish = action.TryFinish();
            };
            var run = fixture.Engine.StartAsync(start.NodeName, "first", cancellationToken: cancellation.Token).GetAwaiter().GetResult();
            Assert.True(run.Started);
            Assert.NotNull(whileDispatching);
            Assert.Equal(FlowStatus.Canceled, whileDispatching.Status);
            Assert.False(lateFinish);
            Assert.Same(whileDispatching, run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
            Assert.False(start.Running);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void RepeatedStopsAndLateBranchNotificationsPublishOnlyTheCommittedResult()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddConnectedStart("Selected");
            var run = fixture.Engine.StartAsync(start.NodeName, "repeat-stop").GetAwaiter().GetResult();
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("repeat-stop"));
            var branch = new CVStartCFC(action);
            using var deferred = action.DeferFlowCompletionNotification();
            fixture.Engine.Stop();
            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Same(action.TerminalResult, result);
            Assert.Equal(FlowStatus.Canceled, result.Status);
            fixture.Engine.Stop();
            Assert.False(action.Completion.IsCompleted);
            Assert.Same(action.Completion, branch.Completion);
            deferred.Dispose();
            Assert.False(branch.TryFinish());
            Assert.False(action.TryFinish());
            Assert.Same(result, branch.TerminalResult);
            Assert.Same(result, action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
            Assert.Same(result, run.Completion.GetAwaiter().GetResult());
        });
    }

    [Fact]
    public void RacingBranchFailureAndRepeatedStopsKeepTheWinningResult()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddConnectedStart("Selected");
            var run = fixture.Engine.StartAsync(start.NodeName, "race-stop").GetAwaiter().GetResult();
            Assert.True(run.Started);
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("race-stop"));
            var branch = new CVStartCFC(action);
            using var deferred = action.DeferFlowCompletionNotification();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> FinishBranchAsync()
            {
                await gate.Task.ConfigureAwait(false);
                return branch.TryFinish(() => branch.Failed("read failed", "Sensor", branch.StartTime, "node-1"));
            }
            async Task StopAsync()
            {
                await gate.Task.ConfigureAwait(false);
                fixture.Engine.Stop();
            }

            var finishing = FinishBranchAsync();
            var racing = Task.WhenAll(finishing, StopAsync(), StopAsync());
            gate.SetResult();
            racing.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

            bool branchWon = finishing.GetAwaiter().GetResult();
            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(branchWon ? FlowStatus.Failed : FlowStatus.Canceled, result.Status);
            Assert.Equal(branchWon ? "node-1" : string.Empty, result.ErrorNodeId);
            Assert.Same(branch.TerminalResult, result);
            Assert.False(action.Completion.IsCompleted);
            Assert.True(action.RuntimeResources.IsDisposed);
            Assert.False(fixture.Engine.IsRunning);
            Assert.False(start.Running);
            deferred.Dispose();
            Assert.Same(result, action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StatusPublicationFailureCannotStrandACommittedRun(bool stop)
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddConnectedStart("Selected");
            start.ThrowOnPublish = true;
            var run = fixture.Engine.StartAsync(start.NodeName, "publish-failure").GetAwaiter().GetResult();
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("publish-failure"));
            if (stop)
                fixture.Engine.Stop();
            else
                Assert.True(action.TryFinish());

            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Same(action.TerminalResult, result);
            Assert.Same(result, action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
            Assert.Equal(stop ? FlowStatus.Canceled : FlowStatus.Completed, result.Status);
            Assert.True(action.RuntimeResources.IsDisposed);
            Assert.False(start.Running);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void ExecutionDeadlinePreservesAnAlreadyCommittedFailureAndItsDiagnosticDetails()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            var start = fixture.AddConnectedStart("Selected");
            var run = fixture.Engine.StartAsync(start.NodeName, "deadline", TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("deadline"));
            using var deferred = action.DeferFlowCompletionNotification();
            action.Failed("read failed", "Sensor", action.StartTime, "node-1");
            Assert.True(action.TryFinish());
            var terminal = run.Completion.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Assert.Equal(FlowStatus.Failed, terminal.Status);
            Assert.False(terminal.IsExecutionTimeout);
            Assert.Equal("read failed", terminal.Message);
            Assert.Equal("node-1", terminal.ErrorNodeId);
            Assert.Equal(action.RuntimeResources.ExecutionId, terminal.ExecutionId);
            Assert.Same(action.TerminalResult, terminal);
            Assert.False(action.Completion.IsCompleted);
            deferred.Dispose();
            Assert.Same(terminal, action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void ExecutionTimeoutStopsTheActiveRun()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddStart("Selected");
            StartSinkNode sink = fixture.Connect(start);
            CVStartCFC? dispatched = null;
            sink.Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is CVStartCFC { IsRunning: true } action)
                    dispatched = action;
            };

            var result = fixture.RunAsync("Selected", "SN-Timeout", TimeSpan.FromMilliseconds(100))
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

            Assert.True(result.Started);
            Assert.Equal(FlowStatus.OverTime, result.Data.Status);
            Assert.True(result.Data.IsExecutionTimeout);
            Assert.NotNull(dispatched);
            Assert.Same(dispatched.TerminalResult, result.Data);
            Assert.Same(result.Data, dispatched.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
            Assert.Equal(dispatched.RuntimeResources.ExecutionId, result.Data.ExecutionId);
            Assert.False(start.Running);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void UnsupportedExecutionTimeoutIsRejectedBeforeTheGraphStarts()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");

            Assert.Throws<ArgumentOutOfRangeException>(() => fixture.RunAsync(
                "Selected", "SN-Oversized", TimeSpan.FromSeconds(4_294_968)).GetAwaiter().GetResult());

            Assert.False(start.Running);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void RejectedStartDoesNotLeakIntoTheNextRun()
    {
        RunInSta(() =>
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-Hans");
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddStart("Selected");

            var rejected = fixture.RunAsync(
                    "Selected",
                    "SN-Rejected",
                    executionTimeout: null)
                .WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.False(rejected.Started);
            Assert.Equal(FlowStatus.Failed, rejected.Data.Status);
            Assert.Equal("未能从“Selected”启动流程。请检查该起点是否已连接后续节点、流程是否仍在运行，以及设备或服务连接是否就绪。", rejected.Data.Message);

            fixture.Connect(start);
            var execution = fixture.RunAsync(
                "Selected",
                "SN-Next",
                executionTimeout: null);
            start.Complete("SN-Next", FlowStatus.Completed);
            var completed = execution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.True(completed.Started);
            Assert.Equal("SN-Next", completed.Data.SerialNumber);
        });
    }

    [Fact]
    public void FirstCommandAndMeasurementUseTheirOwnServiceTopicsWithoutChangingDeviceBindings()
    {
        RunInSta(() =>
        {
            static MQTTServiceInfo Service(string route) => new()
            {
                ServiceType = "TEST", ServiceCode = "Observed",
                PublishTopic = route + "/request", SubscribeTopic = route + "/reply"
            };
            static (TestStartNode start, FlowTestServerNode server) Attach(FlowFixture fixture)
            {
                var start = fixture.AddStart("Start");
                var server = new FlowTestServerNode { Token = "device-binding" };
                server.Create();
                fixture.Editor.Nodes.Add(server);
                Assert.Equal(ConnectionStatus.Connected, start.StartOutput.ConnectOption(server.GetAllInputOptions()[0]));
                return (start, server);
            }

            string route = "first";
            using var direct = new FlowFixture(() => [Service(route)]);
            using var workspace = new FlowFixture(() => [Service("other")]);
            var (start, server) = Attach(direct);
            var (otherStart, otherServer) = Attach(workspace);
            string? send = null;
            string? reply = null;
            server.nodeRunEvent += (_, args) => send = args.SendTopic;
            server.nodeEndEvent += (_, args) => reply = args.RecvTopic;

            start.DispatchCommand(ActionTypeEnum.Start, "direct");
            Assert.True(start.Running);
            Assert.Equal("first/request", send);
            Assert.Equal("first/reply", reply);
            var other = workspace.RunAsync("Start", "workspace");
            Assert.True(otherStart.Running);
            Assert.Equal("other/request", otherServer.GetSendTopic());
            Assert.Equal("first/request", server.GetSendTopic());
            Assert.Equal("device-binding", server.Token);
            otherStart.Complete("workspace", FlowStatus.Completed);
            Assert.True(other.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Data.Succeeded);

            direct.Engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            route = "updated";
            start.DispatchCommand(ActionTypeEnum.Start, "retry");
            Assert.Equal("updated/request", send);
            Assert.Equal("updated/reply", reply);
            direct.Engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            direct.Engine.DetachNodeEditor();
            Assert.Equal(server.DefaultPublishTopic, server.GetSendTopic());
            Assert.Equal("other/reply", otherServer.GetRecvTopic());
        });
    }

    [Fact]
    public void ServiceLookupFailureDoesNotLeaveTheFlowRunningOrBlockRetry()
    {
        RunInSta(() =>
        {
            var lookupError = new InvalidOperationException("service registry unavailable");
            int attempts = 0;
            using var fixture = new FlowFixture(() => ++attempts == 1 ? throw lookupError : []);
            TestStartNode start = fixture.AddConnectedStart("Selected");
            var remote = new FlowTestServerNode();
            remote.Create();
            fixture.Editor.Nodes.Add(remote);
            var local = fixture.RunAsync("Selected", "SN-Local", executionTimeout: null);
            start.Complete("SN-Local", FlowStatus.Completed);
            Assert.Equal(FlowStatus.Completed, local.GetAwaiter().GetResult().Data.Status);
            Assert.Equal(0, attempts);
            Assert.Equal(ConnectionStatus.Connected, start.StartOutput.ConnectOption(remote.GetAllInputOptions()[0]));

            Assert.Same(lookupError, Assert.Throws<InvalidOperationException>(() => fixture.RunAsync(
                "Selected", "SN-Unavailable", executionTimeout: null).GetAwaiter().GetResult()));
            Assert.False(fixture.Engine.IsRunning);
            Assert.False(start.Running);

            var retry = fixture.RunAsync("Selected", "SN-Retry", executionTimeout: null);
            Assert.True(start.Running);
            start.Complete("SN-Retry", FlowStatus.Completed);
            var result = retry.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal("SN-Retry", result.Data.SerialNumber);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartupDispatchFailureReleasesTheRunAndPreservesTheOriginalException(bool cleanupThrows)
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddStart("Selected");
            StartSinkNode sink = fixture.Connect(start);
            using var resource = new MemoryStream();
            var startupError = new InvalidOperationException("downstream startup failed");
            bool failStartup = true;
            int rejectedTransfers = 0;
            sink.Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is not CVStartCFC action)
                    return;
                if (action.IsRunning && failStartup)
                {
                    action.RuntimeResources.Set("probe", resource);
                    throw startupError;
                }
                if (action.FlowStatus == FlowStatus.Failed)
                {
                    rejectedTransfers++;
                    if (cleanupThrows)
                        throw new InvalidOperationException("downstream cleanup failed");
                }
            };
            const string serial = "SN-DISPATCH-RETRY";

            Assert.Same(startupError, Assert.Throws<InvalidOperationException>(() => fixture.RunAsync(
                "Selected", serial, executionTimeout: null).GetAwaiter().GetResult()));

            Assert.False(fixture.Engine.IsRunning);
            Assert.False(start.Running);
            Assert.False(resource.CanRead);
            Assert.Equal(1, rejectedTransfers);

            failStartup = false;
            var retry = fixture.RunAsync("Selected", serial, executionTimeout: null);
            start.Complete(serial, FlowStatus.Completed);
            Assert.Equal(FlowStatus.Completed, retry.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Data.Status);
        });
    }

    [Fact]
    public void ConcurrentRunIsRejectedWithoutStealingTheActiveCompletion()
    {
        RunInSta(() =>
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");

            var firstExecution = fixture.RunAsync(
                "Selected",
                "SN-First",
                executionTimeout: null);
            var rejected = fixture.RunAsync(
                    "Selected",
                    "SN-Second",
                    executionTimeout: null)
                .WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.False(rejected.Started);
            Assert.Equal(FlowStatus.Failed, rejected.Data.Status);
            Assert.Equal("Could not start the flow from “Selected”: a flow is already running. Wait for it to finish or stop it before trying again.", rejected.Data.Message);

            start.Complete("SN-First", FlowStatus.Completed);
            var completed = firstExecution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();
            Assert.Equal("SN-First", completed.Data.SerialNumber);
        });
    }

    [Fact]
    public void LateCompletionFromCanceledRunCannotCompleteTheNextRun()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            using var cancellation = new CancellationTokenSource();

            var canceledExecution = fixture.RunAsync(
                "Selected",
                "SN-Old",
                executionTimeout: null,
                cancellation.Token);
            var lateBranch = new CVStartCFC(Assert.IsType<CVStartCFC>(start.GetCFC("SN-Old")));
            cancellation.Cancel();
            var canceled = canceledExecution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();
            Assert.Equal(FlowStatus.Canceled, canceled.Data.Status);

            var nextExecution = fixture.RunAsync(
                "Selected",
                "SN-New",
                executionTimeout: null);
            Assert.False(lateBranch.TryFinish());
            Assert.Same(canceled.Data, lateBranch.TerminalResult);
            Assert.False(nextExecution.IsCompleted);

            start.Complete("SN-New", FlowStatus.Completed);
            var completed = nextExecution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();
            Assert.Equal("SN-New", completed.Data.SerialNumber);
        });
    }

    [Fact]
    public void DeferredCompletionWinsCancellationAndCannotCompleteARetryWithTheSameSerialNumber()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            const string serialNumber = "SN-Reused";
            using var cancellation = new CancellationTokenSource();

            var firstExecution = fixture.RunAsync(
                "Selected", serialNumber, executionTimeout: null, cancellation.Token);
            CVStartCFC firstAction = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
            using var deferredCompletion = firstAction.DeferFlowCompletionNotification();
            start.Complete(serialNumber, FlowStatus.Completed);
            cancellation.Cancel();
            Assert.Equal(FlowStatus.Completed, firstExecution.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Data.Status);

            var retry = fixture.RunAsync(
                "Selected", serialNumber, executionTimeout: null);
            Assert.NotSame(firstAction, Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber)));
            deferredCompletion.Dispose();
            Assert.True(fixture.Engine.IsRunning);
            Assert.False(retry.IsCompleted);

            start.Complete(serialNumber, FlowStatus.Failed);
            var completed = retry.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(FlowStatus.Failed, completed.Data.Status);
        });
    }

    [Fact]
    public void ThrowingIdleSubscriberCannotPreventRunCompletion()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            int throwingSubscriberCalls = 0;
            fixture.Engine.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(FlowEngineControl.IsRunning) || fixture.Engine.IsRunning)
                    return;
                throwingSubscriberCalls++;
                throw new InvalidOperationException("subscriber failure");
            };

            var execution = fixture.RunAsync(
                "Selected",
                "SN-Subscriber",
                executionTimeout: null);
            start.Complete("SN-Subscriber", FlowStatus.Completed);

            var result = execution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.Equal(1, throwingSubscriberCalls);
            Assert.Equal(FlowStatus.Completed, result.Data.Status);
            Assert.Equal("SN-Subscriber", result.Data.SerialNumber);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    private static void RunInSta(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "STA test thread did not finish.");
        if (exception != null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }

    private sealed class FlowFixture : IDisposable
    {
        private readonly FlowNodeManager _nodeManager = new();

        public FlowFixture(Func<List<MQTTServiceInfo>>? serviceTokensProvider = null)
        {
            Editor = new STNodeEditor();
            Engine = new FlowEngineControl(Editor, false, _nodeManager);
            Engine.ServiceTokensProvider = serviceTokensProvider;
        }


        public STNodeEditor Editor { get; }

        public FlowEngineControl Engine { get; }

        public Task NextRunningNotification(bool expected)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Engine.PropertyChanged += OnChanged;
            return signal.Task;

            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName != nameof(FlowEngineControl.IsRunning) || Engine.IsRunning != expected)
                    return;
                Engine.PropertyChanged -= OnChanged;
                signal.TrySetResult();
            }
        }

        public async Task<(bool Started, FlowRunResult Data)> RunAsync(string name, string serial,
            TimeSpan? executionTimeout = null, CancellationToken cancellationToken = default)
        {
            var run = await Engine.StartMeasurementAsync(name, serial, executionTimeout: executionTimeout, cancellationToken: cancellationToken);
            return (run.Started, await run.Completion);
        }

        public TestStartNode AddStart(string name)
        {
            var start = new TestStartNode(name);
            start.Create();
            Editor.Nodes.Add(start);
            return start;
        }

        public TestStartNode AddConnectedStart(string name)
        {
            TestStartNode start = AddStart(name);
            Connect(start);
            return start;
        }

        public StartSinkNode Connect(TestStartNode start)
        {
            var sink = new StartSinkNode();
            sink.Create();
            Editor.Nodes.Add(sink);
            Assert.Equal(ConnectionStatus.Connected, start.StartOutput.ConnectOption(sink.Input));
            return sink;
        }

        public void Dispose()
        {
            Engine.Stop();
            Engine.Dispose();
            Editor.Dispose();
        }
    }

    private sealed class TestStartNode : BaseStartNode
    {
        public TestStartNode(string name)
            : base("Test start")
        {
            NodeName = name;
        }

        public STNodeOption StartOutput => m_op_start;

        public bool RequiresReady { get; set; }

        public bool ThrowOnPublish { get; set; }

        public override void DoPublishStatus(string msg)
        {
            if (ThrowOnPublish) throw new InvalidOperationException("status publication failed");
        }

        public Func<CancellationToken, Task<bool>>? EnsureReadyHandler { get; set; }

        public override bool RequiresConnectionReady => RequiresReady;

        public override Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default)
        {
            return EnsureReadyHandler?.Invoke(cancellationToken)
                ?? base.EnsureReadyAsync(cancellationToken);
        }

        public void Complete(string serialNumber, FlowStatus status)
        {
            CVStartCFC action = GetCFC(serialNumber)
                ?? throw new InvalidOperationException($"No active flow exists for {serialNumber}.");
            action.TryFinish(() => action.FlowStatus = status);
        }
    }

    private sealed class StartSinkNode : STNode
    {
        public STNodeOption Input { get; private set; } = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
        }
    }
}
