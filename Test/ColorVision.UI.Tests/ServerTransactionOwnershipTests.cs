using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Runtime;
using FlowEngineLib.Start;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class ServerTransactionOwnershipTests
{
    [Theory]
    [InlineData(FlowStatus.Runing)]
    [InlineData(FlowStatus.Canceled)]
    [InlineData(FlowStatus.Completed)]
    public void LateInputCannotChangeTheServerCommandOfASameSerialRetry(FlowStatus lateStatus) => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        CVTransAction first = graph.StartRun();
        var late = new CVStartCFC(first.trans_action);
        graph.StopRun();
        CVTransAction retry = graph.StartRun();
        DateTime commandStarted = retry.startTime = new DateTime(2026, 1, 1);
        late.FlowStatus = lateStatus;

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
    public void ClaimedResponseCanceledInItsCallbackCannotPublishSuccessIntoARetry() => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        RecordingEndNode observer = graph.ObserveResults();
        var ends = Channel.CreateUnbounded<FlowEngineNodeEndEventArgs>();
        graph.Server.nodeEndEvent += (_, args) => ends.Writer.TryWrite(args);
        CVTransAction first = graph.StartRun();
        string firstId = Assert.Single(first.GetActionCommandsSnapshot()).cmd.MsgID;
        CVTransAction? retry = null;
        graph.Server.BeforeResponseReturns = () =>
        {
            graph.StopRun();
            retry = graph.StartRun();
        };

        Assert.True(graph.Server.ReplyTo(first, masterId: 101));

        var firstEnd = ends.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.Equal((firstId, (int?)-4, (FlowFailureKind?)FlowFailureKind.Canceled),
            (firstEnd.RecvMsgId, firstEnd.RecvStatusCode, firstEnd.FailureKind));
        Assert.Empty(observer.RunningOutputs);
        Assert.NotNull(retry);
        Assert.Same(retry, graph.Server.PendingRun);
        string retryId = Assert.Single(retry.GetActionCommandsSnapshot()).cmd.MsgID;

        Assert.True(graph.Server.ReplyTo(retry, masterId: 202));

        var retryEnd = ends.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.Equal((retryId, (int?)0, (FlowFailureKind?)null), (retryEnd.RecvMsgId, retryEnd.RecvStatusCode, retryEnd.FailureKind));
        Assert.Equal((retry.trans_action.RuntimeResources, 202), Assert.Single(observer.RunningOutputs));
        var result = retry.trans_action.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.Equal(FlowStatus.Completed, result.Status);
        Assert.False(ends.Reader.TryRead(out _));
    });

    [Fact]
    public void QueuedResponseCanceledAfterMatchingCannotPublishItsResult() => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        RecordingEndNode observer = graph.ObserveResults();
        var ends = Channel.CreateUnbounded<FlowEngineNodeEndEventArgs>();
        graph.Server.nodeEndEvent += (_, args) => ends.Writer.TryWrite(args);
        CVTransAction first = graph.StartRun();
        var root = Assert.IsType<CVStartCFC>(graph.Start.GetCFC(ServerGraph.SerialNumber));
        string firstId = Assert.Single(first.GetActionCommandsSnapshot()).cmd.MsgID;
        var finishingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan deadline = TimeSpan.FromSeconds(5);
        Task<bool> stop = Task.Run(() => root.TryFinish(() =>
        {
            finishingEntered.TrySetResult();
            finishStop.Task.WaitAsync(deadline).GetAwaiter().GetResult();
            root.SetActionType(ActionTypeEnum.Stop);
        }));
        try
        {
            finishingEntered.Task.WaitAsync(deadline).GetAwaiter().GetResult();
            Assert.True(graph.Server.ReplyTo(first, masterId: 101));
            Assert.Null(graph.Server.PendingRun);
        }
        finally { finishStop.TrySetResult(); }
        Assert.True(stop.WaitAsync(deadline).GetAwaiter().GetResult());

        var outcome = ends.Reader.ReadAsync().AsTask().WaitAsync(deadline).GetAwaiter().GetResult();
        Assert.Equal((firstId, (int?)-4, (FlowFailureKind?)FlowFailureKind.Canceled),
            (outcome.RecvMsgId, outcome.RecvStatusCode, outcome.FailureKind));
        Assert.Empty(observer.RunningOutputs);
        Assert.False(ends.Reader.TryRead(out _));
    });

    [Fact]
    public void IntentionalIgnoreErrorsCommandCanFinishForAnAlreadyStoppedInput() => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        graph.StartRun();
        var stopped = Assert.IsType<CVStartCFC>(graph.Start.GetCFC(ServerGraph.SerialNumber));
        graph.StopRun();
        var result = stopped.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.Equal(FlowStatus.Canceled, result.Status);
        Assert.True(stopped.RuntimeResources.IsDisposed);
        graph.Server.EnableTerminalCleanup();
        var ended = new TaskCompletionSource<FlowEngineNodeEndEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        graph.Server.nodeEndEvent += (_, args) => ended.TrySetResult(args);

        graph.Server.Input.ReceiveData(stopped);
        var cleanup = Assert.IsType<CVTransAction>(graph.Server.PendingRun);
        string commandId = Assert.Single(cleanup.GetActionCommandsSnapshot()).cmd.MsgID;
        Assert.True(graph.Server.ReplyTo(cleanup));

        FlowEngineNodeEndEventArgs outcome = ended.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.Equal((commandId, (int?)0, (FlowFailureKind?)null), (outcome.RecvMsgId, outcome.RecvStatusCode, outcome.FailureKind));
        Assert.Same(result, stopped.TerminalResult);
    });

    [Fact]
    public void RetryCanSendItsFirstCommandBeforeTheRetiredStopReachesTheServer() => StaTest.Run(() =>
    {
        using var graph = new ServerGraph();
        CVTransAction first = graph.StartRun();
        graph.Start.BeforeTerminalTransfer = () => Assert.NotNull(graph.Start.TryStartRun(ServerGraph.SerialNumber));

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

        Assert.True(root.TryFinish());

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

        Assert.True(root.TryFinish());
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
            Assert.NotNull(Start.TryStartRun(SerialNumber));
            return Assert.IsType<CVTransAction>(Server.PendingRun);
        }

        internal void StopRun() => Start.DispatchCommand(ActionTypeEnum.Stop, SerialNumber);

        internal RecordingEndNode ObserveResults()
        {
            var end = new RecordingEndNode();
            end.Create();
            container.Nodes.Add(end);
            Assert.Equal(ConnectionStatus.Connected, Server.GetAllOutputOptions().Single().ConnectOption(end.m_in_start, false));
            return end;
        }

        public void Dispose()
        {
            Start.StopForTeardown();
            Start.Dispose();
            container.Dispose();
        }
    }

    private sealed class RecordingEndNode : CVEndNode
    {
        internal ConcurrentQueue<(FlowRuntimeResources Runtime, int MasterId)> RunningOutputs { get; } = new();

        protected override void DoNodeEnded(CVStartCFC action)
        {
            if (action.IsRunning && action.Data.TryGetValue("MasterId", out object? id))
                RunningOutputs.Enqueue((action.RuntimeResources, Convert.ToInt32(id)));
            base.DoNodeEnded(action);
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

        internal void EnableTerminalCleanup() => _ignoreErrors = true;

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

        internal bool ReplyTo(CVTransAction transaction, int? masterId = null)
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
                ZIndex = request.ZIndex,
                Data = masterId is int id ? new JObject { ["MasterId"] = id, ["MasterResultType"] = 100 } : null,
            });
        }
    }
}
