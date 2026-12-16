using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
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
        graph.Start.Stop(EndGraph.SerialNumber);
        CVStartCFC retry = graph.StartRun();
        int publishedStatuses = graph.Start.PublishedStatuses;

        graph.Start.DoFinishing(retired);

        Assert.Same(retry, graph.Start.GetCFC(EndGraph.SerialNumber));
        Assert.Same(retry, graph.Start.m_op_start.Data);
        Assert.Equal(publishedStatuses, graph.Start.PublishedStatuses);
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
        Assert.Empty(graph.Finished);

        graph.EndInput.TransferData(new CVStartCFC(retry));
        Assert.True(retry.HasFinished);
        Assert.True(retry.RuntimeResources.IsDisposed);
        Assert.Equal(retry.RuntimeResources.ExecutionId, Assert.Single(graph.Finished).ExecutionId);
    });

    [Fact]
    public void DelayedEndAcceptsAnOwningBranchWithADifferentLegacyId() => StaTest.Run(() =>
    {
        using var graph = new EndGraph(endDelay: 25);
        CVStartCFC run = graph.StartRun();
        var branch = new CVStartCFC(run) { Id = run.Id + 1, StartTime = DateTime.Now.AddSeconds(-1) };
        var finished = new TaskCompletionSource<FlowEngineEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        graph.Start.Finished += (_, args) => finished.TrySetResult(args);

        graph.EndInput.TransferData(branch);

        FlowEngineEventArgs result = finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        Assert.Equal(StatusTypeEnum.Completed, result.Status);
        Assert.Equal(run.RuntimeResources.ExecutionId, result.ExecutionId);
        Assert.Null(graph.Start.GetCFC(EndGraph.SerialNumber));
    });

    private sealed class EndGraph : IDisposable
    {
        internal const string SerialNumber = "terminal-retry";
        private readonly CVNodeContainer container = new();
        private readonly int previousEndDelay = CVEndNode.EndDelayMilliseconds;
        internal RecordingStart Start { get; } = new();
        internal STNodeOption EndInput { get; }
        internal List<FlowEngineEventArgs> Finished { get; } = [];

        internal EndGraph(int endDelay = 0)
        {
            var heldBranch = new HeldBranch();
            var end = new CVEndNode();
            foreach (STNode node in new STNode[] { Start, heldBranch, end })
            {
                node.Create();
                container.Nodes.Add(node);
            }
            EndInput = heldBranch.Output;
            Assert.Equal(ConnectionStatus.Connected, Start.m_op_start.ConnectOption(heldBranch.Input, false));
            Assert.Equal(ConnectionStatus.Connected, EndInput.ConnectOption(end.m_in_start, false));
            Start.Finished += (_, args) => Finished.Add(args);
            CVEndNode.EndDelayMilliseconds = endDelay;
        }

        internal CVStartCFC StartRun()
        {
            Assert.True(Start.TryStart(SerialNumber));
            return Assert.IsType<CVStartCFC>(Start.GetCFC(SerialNumber));
        }

        public void Dispose()
        {
            CVEndNode.EndDelayMilliseconds = previousEndDelay;
            Start.StopAll();
            Start.Dispose();
            container.Dispose();
        }
    }

    private sealed class RecordingStart() : BaseStartNode("Terminal ownership test start")
    {
        internal int PublishedStatuses { get; private set; }

        public override void DoPublishStatus(string msg) => PublishedStatuses++;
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
