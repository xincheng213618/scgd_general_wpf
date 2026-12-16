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
    [InlineData(StatusTypeEnum.Completed, FlowStatus.Completed)]
    [InlineData(StatusTypeEnum.Failed, FlowStatus.Failed)]
    [InlineData(StatusTypeEnum.Canceled, FlowStatus.Canceled)]
    [InlineData(StatusTypeEnum.OverTime, FlowStatus.OverTime)]
    public void FinishedAndAwaitUseTheSameTerminalResultDespiteLateChanges(StatusTypeEnum status, FlowStatus expected)
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            const string sn = "SN-Finished";
            int notifications = 0;
            FlowEngineEventArgs? published = null;
            Assert.DoesNotContain(typeof(FlowEngineEventArgs).GetProperties(), property => property.SetMethod?.IsPublic == true);
            fixture.Engine.Finished += (_, data) => { notifications++; published = data; };
            var execution = fixture.RunAsync("Selected", sn, executionTimeout: null);
            var action = Assert.IsType<CVStartCFC>(start.GetCFC(sn));
            bool hasError = status is StatusTypeEnum.Failed or StatusTypeEnum.OverTime;
            using (action.DeferFlowCompletionNotification())
            {
                if (hasError)
                {
                    action.Data["ErrorNodeName"] = "Sensor";
                    action.Data["ErrorNodeId"] = "node-1";
                    action.Data["Msg"] = "read failed";
                }
                start.Complete(sn, status);
                action.SetStatusType(StatusTypeEnum.Paused);
                action.Data["Msg"] = "late change";
                Assert.False(action.TryDoFinishing());
                Assert.False(execution.IsCompleted);
            }

            var result = execution.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(1, notifications);
            Assert.NotNull(published);
            Assert.Same(published, result.Data);
            Assert.Equal(result.Data.Status, published.Status);
            Assert.Equal(result.Data.ExecutionId, published.ExecutionId);
            Assert.Equal(result.Data.Message, published.Message);
            Assert.Equal(result.Data.ErrorNodeId, published.ErrorNodeId);
            Assert.Equal(status, action.FinishedStatus);
            Assert.Equal(expected, FlowControlData.FromEngine(result.Data).FlowStatus);
            Assert.Equal(status, result.Data.Status);
            Assert.False(result.Data.IsExecutionTimeout);
            Assert.Equal(hasError ? "read failed" : status == StatusTypeEnum.Canceled ? "Flow execution was canceled." : string.Empty, result.Data.Message);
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
            start.Complete(executionSerialNumber, StatusTypeEnum.Completed);
            var result = execution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.True(result.Started);
            Assert.Equal(StatusTypeEnum.Completed, result.Data.Status);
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
                    start.Complete(action.SerialNumber, StatusTypeEnum.Completed);
            };

            var result = fixture.RunAsync("Selected", "SN-Inline", executionTimeout: null)
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

            Assert.True(result.Started);
            Assert.Equal(StatusTypeEnum.Completed, result.Data.Status);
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
            start.Complete(serialNumber, StatusTypeEnum.Completed);
            Assert.True(first.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Started);
            start.RequiresReady = true;
            start.Ready = false;
            start.EnsureReadyHandler = _ =>
            {
                previousRun.FireFinished();
                start.Ready = true;
                return Task.FromResult(true);
            };

            var retry = fixture.RunAsync("Selected", serialNumber, executionTimeout: null);

            Assert.NotSame(previousRun, Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber)));
            Assert.False(retry.IsCompleted);
            start.Complete(serialNumber, StatusTypeEnum.Completed);
            var result = retry.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(StatusTypeEnum.Completed, result.Data.Status);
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
                Assert.Equal(StatusTypeEnum.Canceled, fixture.Engine.Stop().Status);
                Assert.Equal(StatusTypeEnum.Canceled, first.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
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
            Task.Run(() => start.Complete(serialNumber, StatusTypeEnum.Failed))
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.False(execution.Completion.IsCompleted);
            Assert.Equal(StatusTypeEnum.Failed, fixture.Engine.Stop().Status);
            cancellation.Cancel();
            var result = execution.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(StatusTypeEnum.Failed, result.Status);
            Assert.Equal(action.RuntimeResources.ExecutionId, result.ExecutionId);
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
            Assert.Equal(StatusTypeEnum.Canceled, result.Data.Status);
            Assert.Equal(0, start.ActiveCount);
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
                initializeRuntimeResources: _ => start.ExecutionBlockReasonProvider = () =>
                {
                    fixture.Engine.Stop();
                    return null;
                }).GetAwaiter().GetResult();

            Assert.False(run.Started);
            Assert.Equal(StatusTypeEnum.Canceled, run.Completion.GetAwaiter().GetResult().Status);
            Assert.Equal(0, dispatched);
            Assert.Equal(0, start.ActiveCount);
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
            Assert.Equal(1, selected.ActiveCount);
            Assert.Equal(0, first.ActiveCount);

            cancellation.Cancel();
            var result = execution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.True(result.Started);
            Assert.Equal(StatusTypeEnum.Canceled, result.Data.Status);
            Assert.Equal(0, selected.ActiveCount);
            Assert.Equal(0, first.ActiveCount);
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
            Assert.Null(fixture.Engine.Stop());
            var canceled = waiting.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.False(canceled.Started);
            Assert.Equal(StatusTypeEnum.Canceled, canceled.Completion.GetAwaiter().GetResult().Status);
            Assert.False(fixture.Engine.IsRunning);
            Assert.Equal(0, start.ActiveCount);

            start.RequiresReady = false;
            var next = fixture.Engine.StartAsync(start.NodeName, "same").GetAwaiter().GetResult();
            Assert.True(next.Started);
            ready.SetResult(true);
            Assert.False(next.Completion.IsCompleted);
            start.Complete("same", StatusTypeEnum.Completed);
            Assert.Equal(StatusTypeEnum.Completed, next.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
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
            int published = 0;
            fixture.Engine.Finished += (_, _) => published++;
            StatusTypeEnum? whileDispatching = null;
            sink.Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is not CVStartCFC { IsRunning: true } action) return;
                if (useToken) cancellation.Cancel();
                else fixture.Engine.Stop();
                whileDispatching = action.FinishedStatus;
                action.TryFinish();
            };
            var run = fixture.Engine.StartAsync(start.NodeName, "first", cancellationToken: cancellation.Token).GetAwaiter().GetResult();
            Assert.True(run.Started);
            Assert.Equal(StatusTypeEnum.Canceled, whileDispatching);
            Assert.Equal(StatusTypeEnum.Canceled, run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            Assert.Equal(1, published);
            Assert.Equal(0, start.ActiveCount);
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
            var published = new List<FlowEngineEventArgs>();
            fixture.Engine.Finished += (_, result) => published.Add(result);
            var run = fixture.Engine.StartAsync(start.NodeName, "repeat-stop").GetAwaiter().GetResult();
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("repeat-stop"));
            var branch = new CVStartCFC(action);
            using var deferred = action.DeferFlowCompletionNotification();
            var stopped = fixture.Engine.Stop();
            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Same(stopped, result);
            Assert.Equal(StatusTypeEnum.Canceled, result.Status);
            Assert.Null(fixture.Engine.Stop());
            Assert.Empty(published);
            deferred.Dispose();
            branch.FireFinished();
            action.FireFinished();
            Assert.Same(result, Assert.Single(published));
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
            FlowEngineEventArgs? published = null;
            fixture.Engine.Finished += (_, args) => published = args;
            var run = fixture.Engine.StartAsync(start.NodeName, "publish-failure").GetAwaiter().GetResult();
            var action = Assert.IsType<CVStartCFC>(start.GetCFC("publish-failure"));
            if (stop)
                fixture.Engine.Stop();
            else
                Assert.True(action.TryFinish());

            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Same(published, result);
            Assert.Equal(stop ? StatusTypeEnum.Canceled : StatusTypeEnum.Completed, result.Status);
            Assert.True(action.RuntimeResources.IsDisposed);
            Assert.Equal(0, start.ActiveCount);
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
            Assert.Equal(StatusTypeEnum.Failed, terminal.Status);
            Assert.False(terminal.IsExecutionTimeout);
            Assert.Equal("read failed", terminal.Message);
            Assert.Equal("node-1", terminal.ErrorNodeId);
            Assert.Equal(action.RuntimeResources.ExecutionId, terminal.ExecutionId);
            Assert.False(fixture.Engine.IsRunning);
        });
    }

    [Fact]
    public void ExecutionTimeoutStopsTheActiveRun()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            FlowEngineEventArgs? published = null;
            fixture.Engine.Finished += (_, args) => published = args;

            var result = fixture.RunAsync(
                    "Selected",
                    "SN-Timeout",
                    TimeSpan.FromMilliseconds(100))
                .WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.True(result.Started);
            Assert.Equal(StatusTypeEnum.OverTime, result.Data.Status);
            Assert.True(FlowControlData.FromEngine(result.Data).IsExecutionTimeout);
            Assert.NotNull(published);
            Assert.True(published.IsExecutionTimeout);
            Assert.Equal(result.Data.Status, published.Status);
            Assert.Equal(result.Data.ExecutionId, published.ExecutionId);
            Assert.Equal(result.Data.Message, published.Message);
            Assert.Equal(0, start.ActiveCount);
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

            Assert.Equal(0, start.ActiveCount);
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
            Assert.Equal(StatusTypeEnum.Failed, rejected.Data.Status);
            Assert.Equal("未能从“Selected”启动流程。请检查该起点是否已连接后续节点、流程是否仍在运行，以及设备或服务连接是否就绪。", rejected.Data.Message);

            fixture.Connect(start);
            var execution = fixture.RunAsync(
                "Selected",
                "SN-Next",
                executionTimeout: null);
            start.Complete("SN-Next", StatusTypeEnum.Completed);
            var completed = execution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.True(completed.Started);
            Assert.Equal("SN-Next", completed.Data.SerialNumber);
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
            start.Complete("SN-Local", StatusTypeEnum.Completed);
            Assert.Equal(StatusTypeEnum.Completed, local.GetAwaiter().GetResult().Data.Status);
            Assert.Equal(0, attempts);
            Assert.Equal(ConnectionStatus.Connected, start.StartOutput.ConnectOption(remote.GetAllInputOptions()[0]));

            Assert.Same(lookupError, Assert.Throws<InvalidOperationException>(() => fixture.RunAsync(
                "Selected", "SN-Unavailable", executionTimeout: null).GetAwaiter().GetResult()));
            Assert.False(fixture.Engine.IsRunning);
            Assert.Equal(0, start.ActiveCount);

            var retry = fixture.RunAsync("Selected", "SN-Retry", executionTimeout: null);
            Assert.Equal(1, start.ActiveCount);
            start.Complete("SN-Retry", StatusTypeEnum.Completed);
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
                if (action.FlowStatus == StatusTypeEnum.Failed)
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
            Assert.Equal(0, start.ActiveCount);
            Assert.False(resource.CanRead);
            Assert.Equal(1, rejectedTransfers);

            failStartup = false;
            var retry = fixture.RunAsync("Selected", serial, executionTimeout: null);
            start.Complete(serial, StatusTypeEnum.Completed);
            Assert.Equal(StatusTypeEnum.Completed, retry.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Data.Status);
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
            Assert.Equal(StatusTypeEnum.Failed, rejected.Data.Status);
            Assert.Equal("Could not start the flow from “Selected”: a flow is already running. Wait for it to finish or stop it before trying again.", rejected.Data.Message);

            start.Complete("SN-First", StatusTypeEnum.Completed);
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
            cancellation.Cancel();
            var canceled = canceledExecution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();
            Assert.Equal(StatusTypeEnum.Canceled, canceled.Data.Status);

            var nextExecution = fixture.RunAsync(
                "Selected",
                "SN-New",
                executionTimeout: null);
            start.RaiseFinished("SN-Old", StatusTypeEnum.Completed);
            Assert.False(nextExecution.IsCompleted);

            start.Complete("SN-New", StatusTypeEnum.Completed);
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
            start.Complete(serialNumber, StatusTypeEnum.Completed);
            cancellation.Cancel();
            Assert.Equal(StatusTypeEnum.Completed, firstExecution.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Data.Status);

            var retry = fixture.RunAsync(
                "Selected", serialNumber, executionTimeout: null);
            Assert.NotSame(firstAction, Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber)));
            deferredCompletion.Dispose();
            Assert.True(fixture.Engine.IsRunning);
            Assert.False(retry.IsCompleted);

            start.Complete(serialNumber, StatusTypeEnum.Failed);
            var completed = retry.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal(StatusTypeEnum.Failed, completed.Data.Status);
        });
    }

    [Fact]
    public void ThrowingSubscriberCannotPreventRunCompletion()
    {
        RunInSta(() =>
        {
            using var fixture = new FlowFixture();
            TestStartNode start = fixture.AddConnectedStart("Selected");
            int throwingSubscriberCalls = 0;
            fixture.Engine.Finished += (_, _) =>
            {
                throwingSubscriberCalls++;
                throw new InvalidOperationException("subscriber failure");
            };

            var execution = fixture.RunAsync(
                "Selected",
                "SN-Subscriber",
                executionTimeout: null);
            start.Complete("SN-Subscriber", StatusTypeEnum.Completed);

            var result = execution.WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();

            Assert.Equal(1, throwingSubscriberCalls);
            Assert.Equal("SN-Subscriber", result.Data.SerialNumber);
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
            _serviceTokensProvider = serviceTokensProvider;
        }

        private readonly Func<List<MQTTServiceInfo>>? _serviceTokensProvider;

        public STNodeEditor Editor { get; }

        public FlowEngineControl Engine { get; }

        public async Task<(bool Started, FlowEngineEventArgs Data)> RunAsync(string name, string serial,
            TimeSpan? executionTimeout = null, CancellationToken cancellationToken = default)
        {
            var run = _serviceTokensProvider == null
                ? await Engine.StartMeasurementAsync(name, serial, executionTimeout: executionTimeout, cancellationToken: cancellationToken)
                : await Engine.StartAsync(name, serial, executionTimeout, cancellationToken, serviceTokensProvider: _serviceTokensProvider);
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

        public int ActiveCount => startActions.Count;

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

        public void Complete(string serialNumber, StatusTypeEnum status)
        {
            CVStartCFC action = GetCFC(serialNumber)
                ?? throw new InvalidOperationException($"No active flow exists for {serialNumber}.");
            action.TryFinish(() => action.SetStatusType(status));
        }

        public void RaiseFinished(string serialNumber, StatusTypeEnum status)
        {
            var action = new CVStartCFC(this, ActionTypeEnum.Start, serialNumber);
            action.SetStatusType(status);
            action.FireFinished();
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
