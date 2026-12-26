using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class FlowRepeatRegionTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(10000)]
    public void SingleRegionEmitsOnlyFinalResultWithoutRecursiveStackGrowth(int count)
    {
        using var graph = new Graph(3);
        Repeat(graph.Nodes.Take(1), count);
        graph.Nodes[0].Work = action => action.Data["value"] = graph.Nodes[0].Count;
        using var action = new RunAction();
        graph.Nodes[0].Input.ReceiveData(action.Value);
        Assert.Equal(count, graph.Nodes[0].Count);
        Assert.Equal(1, graph.Nodes[1].Count);
        Assert.Equal(count, Assert.Single(graph.Nodes[1].Inputs));
        Assert.Equal(1, graph.Nodes[2].Count);
    }

    [Fact]
    public void DelayedAndDuplicateResponsesDoNotLeakIntermediateResults()
    {
        using var graph = new Graph(2);
        Repeat(graph.Nodes.Take(1), 2);
        ProbeNode body = graph.Nodes[0];
        body.Manual = true;
        using var action = new RunAction();
        body.Input.ReceiveData(action.Value);
        Assert.Equal(1, body.Count);
        Assert.Equal(0, graph.Nodes[1].Count);
        CVStartCFC first = body.Pending.Dequeue();
        body.Output.TransferData(first);
        Assert.Equal(2, body.Count);
        Assert.Equal(0, graph.Nodes[1].Count);
        body.Output.TransferData(first);
        Assert.Equal(2, body.Count);
        CVStartCFC last = body.Pending.Dequeue();
        body.Output.TransferData(last);
        body.Output.TransferData(last);
        Assert.Equal(1, graph.Nodes[1].Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldRunCannotOverwriteStateAfterNewStartResetsOrEntersRegion(bool enterRegion)
    {
        using var graph = new Graph(3);
        using var start = new RepeatTestStartNode();
        start.Create();
        start.m_op_start.ConnectOption(graph.Nodes[0].Input, false);
        Repeat(graph.Nodes.Skip(1), 3);
        graph.Nodes[0].Manual = true;
        graph.Nodes[1].Manual = true;
        using var old = new RunAction();
        graph.Nodes[1].Input.ReceiveData(old.Value);
        graph.Nodes[1].Output.TransferData(graph.Nodes[1].Pending.Dequeue());

        // Keep the old resource cleanup pending while a new accepted start clears all display owners.
        using var current = new RunAction();
        start.Begin(current.Value);
        if (enterRegion) graph.Nodes[0].Output.TransferData(graph.Nodes[0].Pending.Dequeue());
        STNodeGroupState expectedState = enterRegion ? STNodeGroupState.Running : STNodeGroupState.Idle;
        string expectedTitle = ((ISTNodeGroupMember)graph.Nodes[1]).GroupTitle;
        Assert.All(graph.Nodes.Skip(1), node => Assert.Equal(expectedState, ((ISTNodeGroupMember)node).GroupState));

        old.Dispose();
        Assert.All(graph.Nodes.Skip(1), node =>
        {
            Assert.Equal(expectedState, ((ISTNodeGroupMember)node).GroupState);
            Assert.Equal(expectedTitle, ((ISTNodeGroupMember)node).GroupTitle);
        });
        start.StopForTeardown();
    }

    private static void Repeat(IEnumerable<ProbeNode> nodes, int count)
    {
        ProbeNode[] members = nodes.ToArray();
        string id = Guid.NewGuid().ToString();
        foreach (ProbeNode node in members) node.SetRepeatRegion(id, count, members.Length);
    }

    private sealed class RunAction : IDisposable
    {
        public CVStartCFC Value { get; }
        public RunAction(int input = 0)
        {
            Value = new CVStartCFC("repeat-test");
            Value.FlowStatus = FlowStatus.Runing;
            Value.Data["value"] = input;
        }
        public void Dispose() => Value.RuntimeResources.Dispose();
    }

    private sealed class RepeatTestStartNode : BaseStartNode
    {
        public RepeatTestStartNode() : base("Repeat test start") { }
        public void Begin(CVStartCFC action) => Assert.True(TryDispatch(action, CancellationToken.None));
    }

    private sealed class Graph : IDisposable
    {
        public ProbeNode[] Nodes { get; }
        public Graph(int count)
        {
            Nodes = Enumerable.Range(0, count).Select(_ => new ProbeNode()).ToArray();
            foreach (ProbeNode node in Nodes) node.Create();
            for (int i = 0; i < count - 1; i++) Nodes[i].Output.ConnectOption(Nodes[i + 1].Input, false);
        }
        public void Dispose() { foreach (ProbeNode node in Nodes) node.Output.DisConnectionAll(); }
    }

    [STNode("Tests")]
    public sealed class ProbeNode : CVCommonNode
    {
        public STNodeOption Input { get; private set; } = null!;
        public STNodeOption Output { get; private set; } = null!;
        public int Count { get; private set; }
        public List<int> Inputs { get; } = new();
        public Queue<CVStartCFC> Pending { get; } = new();
        public CVStartCFC? LastReceived { get; private set; }
        public Action<CVStartCFC>? Work { get; set; }
        public bool Manual { get; set; }
        public ProbeNode() : base("Probe", "Probe", "Probe") { }
        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            Output = OutputOptions.Add("OUT", typeof(CVStartCFC), false);
            Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is not CVStartCFC received) return;
                LastReceived = received;
                if (!received.IsRunning) { Output.TransferData(received); return; }
                var action = new CVStartCFC(received);
                Inputs.Add((int)action.Data["value"]);
                Count++;
                if (Work != null) Work(action);
                else action.Data["value"] = (int)action.Data["value"] + 1;
                if (Manual) Pending.Enqueue(action);
                else Output.TransferData(action);
            };
        }
    }
}
