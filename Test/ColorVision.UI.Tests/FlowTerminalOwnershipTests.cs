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
