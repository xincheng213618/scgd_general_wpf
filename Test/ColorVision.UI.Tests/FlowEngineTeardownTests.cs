using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Start;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Runtime.ExceptionServices;

namespace ColorVision.UI.Tests;

public sealed class FlowEngineTeardownTests
{
    private static readonly TimeSpan LifecycleTestTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearingOrDetachingGraphSettlesRunAfterResourceDisposal(bool detach)
    {
        RunInSta(async () =>
        {
            using var container = new CVNodeContainer();
            using var control = new FlowEngineControl(container, isAutoStartName: false, new FlowNodeManager());
            control.Load(CreateCanvas(new FlowWaitingTestNode()), waitReady: false);
            var start = Assert.Single(container.Nodes.Cast<STNode>().OfType<FlowGraphTestStartNode>());
            var end = Assert.Single(container.Nodes.Cast<STNode>().OfType<FlowWaitingTestNode>());

            using var testCancellation = new CancellationTokenSource();
            FlowEngineRun execution = await control.StartAsync(start.NodeName, "SN-CLEANUP", cancellationToken: testCancellation.Token);
            Assert.True(execution.Started);
            Task<FlowRunResult> run = execution.Completion;
            try
            {
                CVStartCFC action = Assert.IsType<CVStartCFC>(end.LastStartedAction);
                bool? completedDuringDisposal = null;
                using var registration = action.RuntimeResources.StopToken.Register(
                    () => completedDuringDisposal = action.Completion.IsCompleted || run.IsCompleted);

                if (detach)
                    control.DetachNodeEditor();
                else
                    control.FlowClear();

                Assert.False(completedDuringDisposal);
                Assert.True(action.RuntimeResources.IsDisposed);
                Assert.True(action.Completion.IsCompletedSuccessfully);

                FlowRunResult result = await run.WaitAsync(LifecycleTestTimeout);
                Assert.Same(action.TerminalResult, result);
                Assert.Same(await action.Completion, result);
                Assert.Equal(FlowStatus.Canceled, result.Status);
                Assert.False(action.TryFinish());
                Assert.False(control.IsRunning);
            }
            finally
            {
                if (!run.IsCompleted)
                {
                    testCancellation.Cancel();
                    await run.WaitAsync(LifecycleTestTimeout);
                }
            }
        });
    }

    [Fact]
    public void DetachingGraphPreservesDeferredTerminalResultUntilNotification()
    {
        RunInSta(async () =>
        {
            using var container = new CVNodeContainer();
            using var control = new FlowEngineControl(container, isAutoStartName: false, new FlowNodeManager());
            control.Load(CreateCanvas(new FlowWaitingTestNode()), waitReady: false);
            var end = Assert.Single(container.Nodes.Cast<STNode>().OfType<FlowWaitingTestNode>());

            using var testCancellation = new CancellationTokenSource();
            FlowEngineRun execution = await control.StartAsync("FixtureStart", "SN-DETACH-TERMINAL", cancellationToken: testCancellation.Token);
            Assert.True(execution.Started);
            Task<FlowRunResult> run = execution.Completion;
            try
            {
                CVStartCFC action = Assert.IsType<CVStartCFC>(end.LastStartedAction);
                using var deferred = action.DeferFlowCompletionNotification();
                action.Failed("terminal result before detach", "FailedNode", action.StartTime, "failed-id");
                Assert.True(action.TryFinish());

                control.DetachNodeEditor();

                Assert.False(action.Completion.IsCompleted);
                Assert.False(run.IsCompleted);
                Assert.Equal(FlowStatus.Failed, action.TerminalResult.Status);
                deferred.Dispose();
                Assert.True(action.Completion.IsCompletedSuccessfully);

                FlowRunResult result = await run.WaitAsync(LifecycleTestTimeout);
                Assert.Same(action.TerminalResult, result);
                Assert.Same(await action.Completion, result);
                Assert.Equal(FlowStatus.Failed, result.Status);
                Assert.Equal("terminal result before detach", result.Message);
                Assert.Equal("failed-id", result.ErrorNodeId);
            }
            finally
            {
                if (!run.IsCompleted)
                {
                    testCancellation.Cancel();
                    await run.WaitAsync(LifecycleTestTimeout);
                }
            }
        });
    }

    private static byte[] CreateCanvas(STNode terminalNode, BaseStartNode? startNode = null)
    {
        using var editor = new STNodeEditor();
        BaseStartNode start = startNode ?? new FlowGraphTestStartNode();
        start.Create();
        terminalNode.Create();
        editor.Nodes.Add(start);
        editor.Nodes.Add(terminalNode);
        STNodeOption terminalInput = terminalNode
            .GetAllInputOptions()
            .Single(option => option.DataType == typeof(CVStartCFC));
        Assert.Equal(
            ConnectionStatus.Connected,
            start.m_op_start.ConnectOption(terminalInput));
        return editor.GetCanvasData();
    }

    private static void RunInSta(Func<Task> action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (exception != null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}

public sealed class FlowWaitingTestNode : STNode
{
    public int StartedCount { get; private set; }
    public CVStartCFC? LastStartedAction { get; private set; }

    protected override void OnCreate()
    {
        base.OnCreate();
        InputOptions.Add("IN", typeof(CVStartCFC), bSingle: true).DataTransfer += (_, e) =>
        {
            if (e.TargetOption.Data is CVStartCFC { IsRunning: true } action)
            {
                StartedCount++;
                LastStartedAction = action;
            }
        };
    }
}

public sealed class FlowTestServerNode :
    CVBaseServerNode
{
    public FlowTestServerNode()
        : base(
            "Observed server",
            "TEST",
            "Observed",
            "DEV")
    {
    }

    public string ResolvedToken => GetTokenHide();

    protected override void m_in_start_DataTransfer(
        object sender,
        STNodeOptionEventArgs e)
    {
        if (e.TargetOption.Data is not CVStartCFC start)
            return;

        const string messageId = "observed-message";
        nodeRunEvent?.Invoke(
            this,
            new FlowEngineNodeRunEventArgs
            {
                SerialNumber = start.SerialNumber,
                SendMsgId = messageId,
                SendEventName = "Observed",
                SendTopic = GetSendTopic(),
                SendPayload = "{}",
            });
        nodeEndEvent?.Invoke(
            this,
            new FlowEngineNodeEndEventArgs
            {
                SerialNumber = start.SerialNumber,
                RecvMsgId = messageId,
                RecvEventName = "Observed",
                RecvTopic = GetRecvTopic(),
                RecvPayload = "{}",
                RecvStatusCode = 0,
                RecvStatusMessage = "OK",
            });
        m_op_end.TransferData(start);
    }
}
