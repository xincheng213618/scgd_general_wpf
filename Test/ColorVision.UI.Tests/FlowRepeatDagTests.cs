using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Repeat;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class FlowRepeatDagTests
{
    [Fact]
    public void CameraFanOutAndRoiJoinAreTopologicallyOrderedAndRepeatTogether()
    {
        var graph = new DagGraph(3);
        Assert.True(FlowRepeatRegion.TryCreate(new STNode[] { graph.Join, graph.Branch, graph.Source }, out var region, out _));
        Assert.Equal(new[] { graph.Source, graph.Branch, graph.Join }, region.Nodes);
        Assert.Same(graph.Source.Inputs[0], region.Input);
        Assert.Same(graph.Join.Output, region.Output);
        var action = Action();
        try
        {
            graph.Source.Inputs[0].ReceiveData(action);
            Assert.Equal(3, graph.Source.Count);
            Assert.Equal(3, graph.Branch.Count);
            Assert.Equal(new[] { new[] { 1, 101 }, new[] { 2, 102 }, new[] { 3, 103 } }, graph.Join.InputValues);
            Assert.Equal(1, graph.After.Count);
            Assert.Equal(106, Assert.Single(graph.After.InputValues)[0]);
            Assert.All(graph.Members, node => Assert.Equal(STNodeGroupState.Completed, ((ISTNodeGroupMember)node).GroupState));
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void DelayedAndDuplicateBranchesDoNotMixRoundsOrOverwriteAcceptedPortData()
    {
        var graph = new DagGraph(3);
        graph.Branch.Manual = true;
        var action = Action();
        try
        {
            graph.Source.Inputs[0].ReceiveData(action);
            CVStartCFC sourceFirst = graph.Source.LastOutput!;
            CVStartCFC branchFirst = graph.Branch.Pending.Dequeue();
            graph.Source.Output.TransferData(sourceFirst);
            graph.Join.Inputs[0].ReceiveData(new CVStartCFC(sourceFirst));
            Assert.Equal(1, graph.Branch.Count);
            Assert.Equal(0, graph.Join.Count);
            Assert.Equal(1, Value(graph.Join.Inputs[0]));
            graph.Branch.Output.TransferData(branchFirst);
            Assert.Equal(2, graph.Source.Count);
            Assert.Equal(1, graph.Join.Count);
            Assert.Equal(2, Value(graph.Join.Inputs[0]));
            Assert.Null(graph.Join.Inputs[1].Data);

            // TransferData writes source.Data before the repeat guard, so a stale response must restore it.
            graph.Source.Output.TransferData(sourceFirst);
            Assert.Equal(2, Value(graph.Source.Output));
            graph.Branch.Output.TransferData(branchFirst);
            Assert.Null(graph.Branch.Output.Data);
            graph.Join.Inputs[1].ReceiveData(branchFirst);
            Assert.Null(graph.Join.Inputs[1].Data);
            Assert.Equal(1, graph.Join.Count);
            graph.Branch.Output.TransferData(graph.Branch.Pending.Dequeue());
            Assert.Equal(3, graph.Source.Count);
            graph.Branch.Output.TransferData(graph.Branch.Pending.Dequeue());
            graph.Branch.Output.TransferData(branchFirst);
            Assert.Equal(103, Value(graph.Branch.Output));
            Assert.Equal(new[] { new[] { 1, 101 }, new[] { 2, 102 }, new[] { 3, 103 } }, graph.Join.InputValues);
            Assert.Equal(1, graph.After.Count);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    private static CVStartCFC Action()
    {
        var action = new CVStartCFC(Guid.NewGuid().ToString()) { FlowStatus = FlowStatus.Runing };
        action.Data["value"] = 0;
        return action;
    }

    private static int Value(STNodeOption option) => (int)((CVStartCFC)option.Data).Data["value"];
    private static void Connect(STNodeOption output, STNodeOption input) => Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(input, false));
    private static Probe Node(string name, int inputs = 1) { var node = new Probe(name, inputs); node.Create(); return node; }
    private static void Repeat(Probe[] nodes, int count)
    {
        string id = Guid.NewGuid().ToString();
        foreach (var node in nodes) node.SetRepeatRegion(id, count, nodes.Length);
    }

    private sealed class DagGraph
    {
        public Probe Source { get; } = Node("camera");
        public Probe Branch { get; } = Node("ROI");
        public Probe Join { get; } = Node("AI", 2);
        public Probe After { get; } = Node("after");
        public Probe[] Members => new[] { Source, Branch, Join };
        public DagGraph(int count)
        {
            Connect(Source.Output, Branch.Inputs[0]);
            Connect(Source.Output, Join.Inputs[0]);
            Connect(Branch.Output, Join.Inputs[1]);
            Connect(Join.Output, After.Inputs[0]);
            Repeat(Members, count);
            Source.Work = (node, action) => action.Data["value"] = node.Count;
            Branch.Work = (_, action) => action.Data["value"] = (int)action.Data["value"] + 100;
            Join.Work = (node, action) => action.Data["value"] = node.InputValues[^1].Sum();
        }
    }

    private sealed class Probe : CVCommonNode
    {
        private readonly int inputCount;
        public STNodeOption[] Inputs { get; private set; } = null!;
        public STNodeOption Output { get; private set; } = null!;
        public int Count { get; private set; }
        public int ArrivalCount { get; private set; }
        public bool Manual { get; set; }
        public CVStartCFC? LastOutput { get; private set; }
        public List<int[]> InputValues { get; } = new();
        public Queue<CVStartCFC> Pending { get; } = new();
        public Action<Probe, CVStartCFC>? Work { get; set; }
        public Probe(string title, int inputCount) : base(title, "DagProbe", title) => this.inputCount = inputCount;
        protected override void OnCreate()
        {
            base.OnCreate();
            Inputs = Enumerable.Range(0, inputCount).Select(index => InputOptions.Add("IN_" + index, typeof(CVStartCFC), true)).ToArray();
            Output = OutputOptions.Add("OUT", typeof(CVStartCFC), false);
            foreach (var input in Inputs)
                input.DataTransfer += (_, args) =>
                {
                    if (args.TargetOption.Data is not CVStartCFC received || !received.IsRunning) return;
                    input.Data = new CVStartCFC(received);
                    ArrivalCount++;
                    if (Inputs.Any(port => port.Data is not CVStartCFC value || !value.IsSameExecutionIteration(received))) return;
                    InputValues.Add(Inputs.Select(Value).ToArray());
                    Count++;
                    var action = new CVStartCFC(received);
                    Work?.Invoke(this, action);
                    LastOutput = action;
                    if (Manual) Pending.Enqueue(action);
                    else Output.TransferData(action);
                };
        }
    }
}
