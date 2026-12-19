#pragma warning disable CA1707,CA1861
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public class FlowEngineControlLifecycleTests
{
    [Fact]
    public void UnsafeSerialNumberUsesOneIdentityForStartLookupAndStop()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var control = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
            var start = CreateConnectedStart(editor, "SafeSN");

            var run = control.StartAsync("SafeSN", "P5QD0L??GLJ002Q").GetAwaiter().GetResult();
            Assert.True(run.Started);
            CVStartCFC action = Assert.IsType<CVStartCFC>(start.GetCFC("P5QD0L__GLJ002Q"));
            Assert.Equal("P5QD0L__GLJ002Q", action.SerialNumber);
            Assert.Same(action, start.GetCFC("P5QD0L??GLJ002Q"));

            control.Stop();
            var result = AwaitResult(run);
            Assert.Equal(FlowStatus.Canceled, result.Status);
            Assert.Equal(action.SerialNumber, result.SerialNumber);
            Assert.Same(action.TerminalResult, result);

            Assert.False(start.Running);
            Assert.False(control.IsRunning);
        });
    }

    [Theory]
    [InlineData("SN_1")]
    [InlineData("SN-2")]
    public void ASecondStartCannotReplaceTheCurrentActionAndCanRetryAfterStop(string requestedSerial)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var start = CreateConnectedStart(editor);
            var active = Assert.IsType<CVStartCFC>(start.TryStartRun("SN?1"));

            Assert.Null(start.TryStartRun(requestedSerial));
            Assert.Same(active, start.GetCFC("SN_1"));
            Assert.Null(start.GetCFC("SN-2"));
            Assert.False(active.Completion.IsCompleted);
            Assert.False(active.RuntimeResources.IsDisposed);

            start.DispatchCommand(ActionTypeEnum.Stop, "SN?1");
            Assert.Equal(FlowStatus.Canceled, active.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            Assert.True(active.RuntimeResources.IsDisposed);
            var retry = Assert.IsType<CVStartCFC>(start.TryStartRun(requestedSerial));
            Assert.NotEqual(active.RuntimeResources.ExecutionId, retry.RuntimeResources.ExecutionId);
            Assert.True(retry.TryFinish());
        });
    }

    [Fact]
    public void StoppingAnActiveFlowReleasesResourcesAndRejectsLateCompletionAfterSameSerialRestart()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var control = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
            var start = CreateConnectedStart(editor);
            const string serialNumber = "SN-REUSED";

            var firstRun = control.StartAsync(start.NodeName, serialNumber).GetAwaiter().GetResult();
            Assert.True(firstRun.Started);
            CVStartCFC first = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
            var lateBranch = new CVStartCFC(first);
            var resource = new DisposableProbe();
            first.RuntimeResources.Set("resource", resource);

            control.Stop();
            var canceled = AwaitResult(firstRun);

            Assert.True(first.RuntimeResources.StopToken.IsCancellationRequested);
            Assert.True(resource.IsDisposed);
            Assert.Equal(FlowStatus.Canceled, canceled.Status);
            Assert.Same(first.TerminalResult, canceled);
            Assert.False(control.IsRunning);
            var retry = control.StartAsync(start.NodeName, serialNumber).GetAwaiter().GetResult();
            Assert.True(retry.Started);
            CVStartCFC next = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));

            Assert.False(lateBranch.TryFinish());
            Assert.Same(canceled, lateBranch.TerminalResult);
            Assert.Same(next, start.GetCFC(serialNumber));
            Assert.True(control.IsRunning);
            Assert.False(retry.Completion.IsCompleted);
            Assert.True(next.TryFinish());
            var completed = AwaitResult(retry);
            Assert.Equal(FlowStatus.Completed, completed.Status);
            Assert.Same(next.TerminalResult, completed);
            Assert.NotEqual(canceled.ExecutionId, completed.ExecutionId);
            Assert.False(control.IsRunning);
        });
    }

    [Fact]
    public void StopForTeardownRejectsNewActionsUntilTeardownCompletes()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var start = CreateConnectedStart(editor);
            var activeAction = Assert.IsType<CVStartCFC>(start.TryStartRun("SN-1"));
            using var resource = new BlockingDisposableProbe();
            activeAction.RuntimeResources.Set("blocking", resource);

            Task stopTask = Task.Run(start.StopForTeardown);
            try
            {
                Assert.True(resource.Entered.Wait(TimeSpan.FromSeconds(5)));
                Assert.False(activeAction.Completion.IsCompleted);
                Assert.Null(start.TryStartRun("SN-2"));
            }
            finally
            {
                resource.Release.Set();
            }

            stopTask.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert.False(start.Running);
            Assert.True(activeAction.RuntimeResources.IsDisposed);
            Assert.Equal(FlowStatus.Canceled, activeAction.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            var retry = Assert.IsType<CVStartCFC>(start.TryStartRun("SN-2"));
            Assert.True(retry.TryFinish());
        });
    }

    private static FlowRunResult AwaitResult(FlowEngineRun run) =>
        run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

    private static TestStartNode CreateStartNode(string name)
    {
        var node = new TestStartNode(name);
        node.Create();
        return node;
    }

    private static TestStartNode CreateConnectedStart(STNodeEditor editor, string name = "Start")
    {
        var start = CreateStartNode(name);
        var sink = new StartSinkNode();
        sink.Create();
        editor.Nodes.Add(start);
        editor.Nodes.Add(sink);
        Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(sink.Input));
        return start;
    }

    private sealed class InspectableFlowEngineControl : FlowEngineControl
    {
        public InspectableFlowEngineControl(bool isAutoStartName, FlowNodeManager nodeManager)
            : base(isAutoStartName, nodeManager)
        {
        }

        public InspectableFlowEngineControl(STNodeEditor nodeEditor, bool isAutoStartName, FlowNodeManager nodeManager)
            : base(nodeEditor, isAutoStartName, nodeManager)
        {
        }

        public string[] GetServiceCodes(string serviceType)
        {
            return services.TryGetValue(serviceType, out ServiceNode? service)
                ? service.MQTTServices.Keys.OrderBy(code => code).ToArray()
                : Array.Empty<string>();
        }

        public int LoadedCanvasCount => loadedCanvas.Count;

        public void SeedLoadedCanvasCache()
        {
            loadedCanvas["cached"] = new byte[] { 1 };
        }
    }

    private sealed class TestStartNode : BaseStartNode
    {
        public TestStartNode(string name)
            : base("Test start")
        {
            NodeName = name;
        }

        public int PublishFailures { get; private set; }

        public bool ThrowOnPublish { get; set; }

        public bool RequiresReady { get; set; }

        public bool RecordLayoutThreads { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<int> LayoutThreadIds { get; } = new();

        public int EnsureReadyCallCount { get; private set; }

        public Func<CancellationToken, Task<bool>>? EnsureReadyHandler { get; set; }

        public override bool RequiresConnectionReady => RequiresReady;

        public override Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default)
        {
            EnsureReadyCallCount++;
            return EnsureReadyHandler?.Invoke(cancellationToken) ?? base.EnsureReadyAsync(cancellationToken);
        }

        public override void DoPublishStatus(string msg)
        {
            if (ThrowOnPublish)
            {
                PublishFailures++;
                throw new InvalidOperationException("Test finishing failure.");
            }
        }

        protected override System.Drawing.Size GetDefaultNodeSize(System.Drawing.Graphics graphics)
        {
            if (RecordLayoutThreads)
            {
                LayoutThreadIds.Enqueue(Environment.CurrentManagedThreadId);
            }
            return base.GetDefaultNodeSize(graphics);
        }
    }

    private sealed class DisposableProbe : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    private sealed class BlockingDisposableProbe : IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public void Dispose()
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class StartSinkNode : STNode
    {
        public STNodeOption Input { get; private set; } = STNodeOption.Empty;

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), bSingle: false);
        }
    }
}
