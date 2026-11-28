using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Start;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class ServerTransactionOwnershipTests
{
    [Theory]
    [InlineData(StatusTypeEnum.Runing)]
    [InlineData(StatusTypeEnum.Canceled)]
    [InlineData(StatusTypeEnum.Completed)]
    public void LateInputCannotChangeTheServerCommandOfASameSerialRetry(StatusTypeEnum lateStatus) => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        CVTransAction first = graph.StartRun();
        var late = new CVStartCFC(first.trans_action);
        graph.StopRun();
        CVTransAction retry = graph.StartRun();
        DateTime commandStarted = retry.startTime = new DateTime(2026, 1, 1);
        late.SetStatusType(lateStatus);

        graph.Server.Input.ReceiveData(late);

        Assert.Same(retry, graph.Server.PendingRun);
        Assert.False(retry.IsCanceled);
        Assert.Equal(commandStarted, retry.startTime);
        Assert.True(graph.Server.ReplyTo(retry));
    });

    [Fact]
    public void CompletedResponseCannotRemoveARetryAdmittedDuringResponseHandling() => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        CVTransAction first = graph.StartRun();
        CVTransAction? retry = null;
        graph.Server.BeforeResponseReturns = () =>
        {
            graph.StopRun();
            retry = graph.StartRun();
        };

        Assert.True(graph.Server.ReplyTo(first));

        Assert.NotNull(retry);
        Assert.Same(retry, graph.Server.PendingRun);
        Assert.True(graph.Server.ReplyTo(retry));
    });

    [Fact]
    public void RetryCanSendItsFirstCommandBeforeTheRetiredStopReachesTheServer() => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        CVTransAction first = graph.StartRun();
        graph.Start.BeforeTerminalTransfer = () => Assert.True(graph.Start.TryStart(ServerGraph.SerialNumber));

        graph.StopRun();

        CVTransAction retry = Assert.IsType<CVTransAction>(graph.Server.PendingRun);
        CVStartCFC active = Assert.IsType<CVStartCFC>(graph.Start.GetCFC(ServerGraph.SerialNumber));
        Assert.NotSame(first, retry);
        Assert.Same(active.RuntimeResources, retry.trans_action.RuntimeResources);
        Assert.True(first.IsCanceled);
        Assert.True(graph.Server.ReplyTo(retry));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedFlowCallsTheReleaseOverrideWithItsOwnTransaction(bool restartInOverride) => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        CVTransAction first = graph.StartRun();
        CVStartCFC root = Assert.IsType<CVStartCFC>(graph.Start.GetCFC(ServerGraph.SerialNumber));
        CVTransAction? retry = null;
        if (restartInOverride)
            graph.Server.BeforeRelease = () => retry = graph.StartRun();

        Assert.True(root.TryDoFinishing());

        Assert.Equal(1, graph.Server.ReleaseCount);
        Assert.Same(retry, graph.Server.PendingRun);
        if (restartInOverride)
        {
            Assert.NotNull(retry);
            Assert.NotSame(first, retry);
            Assert.True(graph.Server.ReplyTo(retry));
        }
    });

    [Fact]
    public void DeferredBaseReleaseFromAnOverrideCannotRemoveTheRetry() => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        var resumeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        graph.Server.ReleaseGate = resumeRelease.Task;
        graph.StartRun();
        CVStartCFC root = Assert.IsType<CVStartCFC>(graph.Start.GetCFC(ServerGraph.SerialNumber));

        Assert.True(root.TryDoFinishing());
        Task release = Assert.IsAssignableFrom<Task>(graph.Server.DeferredRelease);
        CVTransAction retry = graph.StartRun();
        resumeRelease.SetResult();
        release.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

        Assert.Same(retry, graph.Server.PendingRun);
        Assert.True(graph.Server.ReplyTo(retry));
    });

    private sealed class ServerGraph : IDisposable
    {
        internal const string SerialNumber = "service-retry";
        private readonly CVNodeContainer container = new();
        internal TestStartNode Start { get; } = new();
        internal ServerProbe Server { get; } = new();

        internal ServerGraph()
        {
            Start.Create();
            Server.Create();
            container.Nodes.Add(Start);
            container.Nodes.Add(Server);
            Assert.Equal(ConnectionStatus.Connected, Start.m_op_start.ConnectOption(Server.Input, false));
        }

        internal CVTransAction StartRun()
        {
            Assert.True(Start.TryStart(SerialNumber));
            return Assert.IsType<CVTransAction>(Server.PendingRun);
        }

        internal void StopRun() => Start.Stop(SerialNumber);

        public void Dispose()
        {
            Start.StopAll();
            Start.Dispose();
            container.Dispose();
        }
    }

    private sealed class TestStartNode() : BaseStartNode("Server transaction test start")
    {
        internal Action? BeforeTerminalTransfer { get; set; }

        protected override bool OnOutputDataTransfer(STNodeOption output)
        {
            if (output == m_op_start && output.Data is CVStartCFC { HasFinished: true } terminal && BeforeTerminalTransfer is { } before)
            {
                BeforeTerminalTransfer = null;
                before();
                output.Data = terminal;
            }
            return base.OnOutputDataTransfer(output);
        }
    }

    private sealed class ServerProbe() : CVBaseServerNode("Server transaction test", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
    {
        internal STNodeOption Input => m_in_start;
        internal CVTransAction? PendingRun => m_trans_action.GetValueOrDefault(ServerGraph.SerialNumber);
        internal Action? BeforeResponseReturns { get; set; }
        internal Action? BeforeRelease { get; set; }
        internal Task? ReleaseGate { get; set; }
        internal Task? DeferredRelease { get; private set; }
        internal int ReleaseCount { get; private set; }

        protected override FlowLocalExecution? CreateLocalExecution(CVMQTTRequest request) => null;

        protected override void release(string serialNumber)
        {
            ReleaseCount++;
            BeforeRelease?.Invoke();
            if (ReleaseGate is { } gate)
                DeferredRelease = FinishDeferredRelease(gate, serialNumber);
            else
                base.release(serialNumber);
        }

        private async Task FinishDeferredRelease(Task gate, string serialNumber)
        {
            await gate.ConfigureAwait(false);
            base.release(serialNumber);
        }

        protected override void OnServerResponse(CVServerResponse response, CVStartCFC action)
        {
            base.OnServerResponse(response, action);
            Action? before = BeforeResponseReturns;
            BeforeResponseReturns = null;
            before?.Invoke();
        }

        internal bool ReplyTo(CVTransAction transaction)
        {
            CVMQTTRequest request = Assert.Single(transaction.GetActionCommandsSnapshot()).cmd;
            return DoServerStatusRecv(new CVBaseDataFlowResp
            {
                Code = 0,
                Message = "ok",
                DeviceNodeCode = NodeID,
                SerialNumber = request.SerialNumber,
                MsgID = request.MsgID,
                EventName = request.EventName,
                ZIndex = request.ZIndex
            });
        }
    }
}
