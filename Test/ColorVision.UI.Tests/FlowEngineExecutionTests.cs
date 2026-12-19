#pragma warning disable CA1707
using ColorVision.Engine.FlowProcessing;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System.Globalization;
using System.Runtime.ExceptionServices;

namespace ColorVision.UI.Tests;

public class FlowEngineExecutionTests
{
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
