using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Start;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class FlowTerminalOwnershipTests
{
    [Fact]
    public void RepeatedStartFinishingCallbackDoesNotUnregisterOrPublishForTheRetry() => StaTest.Run(() =>
    {
        using var graph = new EndGraph();
        CVStartCFC retired = graph.StartRun();
        graph.Start.DispatchCommand(ActionTypeEnum.Stop, EndGraph.SerialNumber);
        var canceled = retired.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        Assert.Equal(FlowStatus.Canceled, canceled.Status);
        CVStartCFC retry = graph.StartRun();
        int publishedStatuses = graph.Start.PublishedStatuses;

        Assert.False(retired.TryFinish());
        graph.Start.DoFinishing(retired);

        Assert.Same(retry, graph.Start.GetCFC(EndGraph.SerialNumber));
        Assert.Same(retry, graph.Start.m_op_start.Data);
        Assert.Equal(publishedStatuses, graph.Start.PublishedStatuses);
        Assert.Same(canceled, retired.TerminalResult);
        Assert.False(retry.Completion.IsCompleted);
    });

    [Fact]
    public void EndRejectsAnIndependentActionWithTheActiveSerialAndLegacyId() => StaTest.Run(() =>
    {
        using var graph = new EndGraph(endDelay: 0);
        CVStartCFC retry = graph.StartRun();
        var unrelated = new CVStartCFC(graph.Start, ActionTypeEnum.Start, retry.SerialNumber) { Id = retry.Id };
        using var unrelatedResources = unrelated.RuntimeResources;

        graph.EndInput.TransferData(unrelated);

        Assert.False(unrelated.HasFinished);
        Assert.Same(retry, graph.Start.GetCFC(EndGraph.SerialNumber));
        Assert.False(retry.Completion.IsCompleted);
        Assert.False(unrelated.Completion.IsCompleted);

        graph.EndInput.TransferData(new CVStartCFC(retry));
        Assert.True(retry.HasFinished);
        Assert.True(retry.RuntimeResources.IsDisposed);
        Assert.True(retry.Completion.IsCompletedSuccessfully);
        var result = retry.Completion.GetAwaiter().GetResult();
        Assert.Equal(FlowStatus.Completed, result.Status);
        Assert.Equal(retry.RuntimeResources.ExecutionId, result.ExecutionId);
        Assert.Same(retry.TerminalResult, result);
        Assert.False(unrelated.Completion.IsCompleted);
    });

    [Fact]
    public void DelayedEndAcceptsAnOwningBranchWithADifferentLegacyId() => StaTest.Run(() =>
    {
        using var graph = new EndGraph(endDelay: 25);
        CVStartCFC run = graph.StartRun();
        var branch = new CVStartCFC(run) { Id = run.Id + 1, StartTime = DateTime.Now.AddSeconds(-1) };

        graph.EndInput.TransferData(branch);

        var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        Assert.Same(branch.TerminalResult, result);
        Assert.Same(branch.Completion, run.Completion);
        Assert.Equal(FlowStatus.Completed, result.Status);
        Assert.Equal(run.RuntimeResources.ExecutionId, result.ExecutionId);
        Assert.Null(graph.Start.GetCFC(EndGraph.SerialNumber));
    });

    [Theory]
    [InlineData(false, ActionTypeEnum.Start, FlowStatus.Completed)]
    [InlineData(true, ActionTypeEnum.Start, FlowStatus.Completed)]
    [InlineData(false, ActionTypeEnum.Stop, FlowStatus.Canceled)]
    [InlineData(true, ActionTypeEnum.Fail, FlowStatus.Failed)]
    public void PauseReachingAnEndKeepsTheRunOpenForTheNextCommand(
        bool explicitTermination, ActionTypeEnum next, FlowStatus expected) => StaTest.Run(() =>
    {
        using var graph = new EndGraph(explicitTermination: explicitTermination);
        var run = graph.StartRun();
        graph.Start.DispatchCommand(ActionTypeEnum.Pause, run.SerialNumber);
        graph.EndInput.TransferData(run);

        Assert.True(run.IsPaused);
        Assert.Same(run, graph.Start.GetCFC(run.SerialNumber));
        Assert.False(run.Completion.IsCompleted);
        Assert.False(run.RuntimeResources.IsDisposed);
        Assert.False(run.Data.ContainsKey("TerminationReason"));
        Assert.Equal(default, run.EndTime);
        Assert.Equal(0, graph.Start.PublishedStatuses);

        graph.Start.DispatchCommand(next, run.SerialNumber);
        if (next == ActionTypeEnum.Start)
            graph.EndInput.TransferData(run);

        Assert.True(run.Completion.IsCompletedSuccessfully);
        Assert.Equal(expected, run.TerminalResult.Status);
        Assert.True(run.RuntimeResources.IsDisposed);
        Assert.Equal(1, graph.Start.PublishedStatuses);
    });

    [Theory]
    [InlineData("stop", FlowStatus.Canceled)]
    [InlineData("Fail", FlowStatus.Failed)]
    public void ServiceCommandsOnlyChangeTheMatchingRun(string terminal, FlowStatus status) => StaTest.Run(() =>
    {
        using var graph = new EndGraph();
        using var engine = graph.AttachEngine();
        var start = graph.Start;
        const string serial = "batch?1";
        const string normalized = "batch_1";
        void Send(string command, string sn) => start.DispatchCommand(
            Assert.IsType<ActionTypeEnum>(MQTTStartNode.ParseCommand(command)), sn);

        Assert.Null(MQTTStartNode.ParseCommand("0"));
        Assert.Null(MQTTStartNode.ParseCommand("unknown"));
        Send("Pause", serial);
        Assert.False(start.Running);
        Send("START", serial);
        var action = Assert.IsType<CVStartCFC>(start.GetCFC(normalized));
        Send("pause", "other");
        Send(terminal, "other");
        Assert.True(action.IsRunning);
        Send("PAUSE", normalized);
        Assert.True(action.IsPaused);
        Send("Start", serial);
        Assert.True(action.IsRunning);
        Assert.Same(action, start.GetCFC(normalized));
        Assert.False(action.RuntimeResources.IsDisposed);
        Assert.Equal(0, start.PublishedStatuses);

        Send(terminal, serial);
        Send(terminal, normalized);
        var result = action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        Assert.Equal(status, result.Status);
        Assert.Equal(normalized, action.TerminalResult.SerialNumber);
        Assert.True(action.RuntimeResources.IsDisposed);
        Assert.Equal(1, start.PublishedStatuses);
        Assert.False(start.Running);
    });

    [Fact]
    public void EveryCopyStopsAcceptingLocalResultsBeforeTheFirstCleanupCallback() => StaTest.Run(() =>
    {
        using var graph = new EndGraph();
        var root = graph.StartRun();
        var sibling = new CVStartCFC(root);
        var winner = new CVStartCFC(root);
        Assert.False(sibling.ShouldStop);
        bool? stoppedDuringCleanup = null;
        bool? disposedDuringCleanup = null;
        graph.Start.Publishing = () =>
        {
            stoppedDuringCleanup = sibling.ShouldStop;
            disposedDuringCleanup = sibling.RuntimeResources.IsDisposed;
            var late = new CVTransAction(sibling);
            late.NodeFailed("late failure", "late-node");
            late.NodeOverTime("late-node");
        };

        Assert.True(winner.TryFinish());
        Assert.True(stoppedDuringCleanup);
        Assert.False(disposedDuringCleanup);
        Assert.True(sibling.HasFinished);
        Assert.True(sibling.RuntimeResources.IsDisposed);
        Assert.False(sibling.Data.ContainsKey("ErrorNodeName"));
        Assert.Equal(FlowStatus.Completed, root.TerminalResult.Status);
        Assert.Same(root.TerminalResult, sibling.TerminalResult);
        Assert.Equal(1, graph.Start.PublishedStatuses);
    });

    private sealed class EndGraph : IDisposable
    {
        internal const string SerialNumber = "terminal-retry";
        private readonly CVNodeContainer container = new();
        private readonly int previousEndDelay = CVEndNode.EndDelayMilliseconds;
        internal RecordingStart Start { get; } = new();
        internal STNodeOption EndInput { get; }

        internal EndGraph(int endDelay = 0, bool explicitTermination = false)
        {
            var heldBranch = new HeldBranch();
            STNode end = explicitTermination ? new FlowTerminationNode() : new CVEndNode();
            foreach (STNode node in new STNode[] { Start, heldBranch, end })
            {
                node.Create();
                container.Nodes.Add(node);
            }
            EndInput = heldBranch.Output;
            Assert.Equal(ConnectionStatus.Connected, Start.m_op_start.ConnectOption(heldBranch.Input, false));
            Assert.Equal(ConnectionStatus.Connected, EndInput.ConnectOption(end.GetAllInputOptions()[0], false));
            CVEndNode.EndDelayMilliseconds = endDelay;
        }

        internal FlowEngineControl AttachEngine() => new(container, false, new FlowNodeManager());

        internal CVStartCFC StartRun() => Assert.IsType<CVStartCFC>(Start.TryStartRun(SerialNumber));

        public void Dispose()
        {
            CVEndNode.EndDelayMilliseconds = previousEndDelay;
            Start.StopForTeardown();
            Start.Dispose();
            container.Dispose();
        }
    }

    private sealed class RecordingStart() : BaseStartNode("Terminal ownership test start")
    {
        internal int PublishedStatuses { get; private set; }

        internal Action? Publishing { get; set; }

        public override void DoPublishStatus(string msg)
        {
            PublishedStatuses++;
            Publishing?.Invoke();
        }
    }

    private sealed class HeldBranch : STNode
    {
        internal STNodeOption Input { get; private set; } = null!;
        internal STNodeOption Output { get; private set; } = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            Output = OutputOptions.Add("OUT", typeof(CVStartCFC), false);
        }
    }
}
