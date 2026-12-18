using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Start;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class LegacyLoopFeedbackTests
{
    [Fact]
    public void RetiredLoopFeedbackCannotAdvanceARetryWithTheSameSerialNumber() => StaTest.Run(() =>
    {
        const string serialNumber = "loop-retry";
        using var graph = new LoopGraph();
        LoopNode loop = graph.AddLoop("first-loop");
        using var control = graph.CreateControl();
        var run = control.StartReadyRun(graph.Start.NodeName, serialNumber);
        HeldFeedback retired = Assert.Single(graph.Start.Feedback);
        CVStartCFC firstAction = Assert.IsType<CVStartCFC>(graph.Start.GetCFC(serialNumber));
        Assert.Equal(1, ReadStep(loop));

        control.Stop();
        Assert.Equal(FlowStatus.Canceled, run.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult().Status);
        Assert.True(firstAction.RuntimeResources.IsDisposed);
        control.StartReadyRun(graph.Start.NodeName, serialNumber);
        HeldFeedback active = Assert.Single(graph.Start.Feedback, item => !ReferenceEquals(item, retired));
        Assert.Equal(1, ReadStep(loop));
        var duplicate = new CVLoopCFC(ReadOutput(loop), loop.NodeName);
        Assert.Equal(new[] { "NodeName", "SerialNumber" }, JObject.FromObject(active.Packet).Properties().Select(property => property.Name).Order());

        retired.Deliver();

        Assert.Equal(1, ReadStep(loop));
        active.Deliver();
        Assert.Equal(2, ReadStep(loop));
        active.Source.TransferData(duplicate);
        active.Deliver();
        Assert.Equal(2, ReadStep(loop));
    });

    [Fact]
    public void LoopFeedbackOnlyAdvancesTheNamedTargetOnASharedOutput() => StaTest.Run(() =>
    {
        using var graph = new LoopGraph();
        LoopNode first = graph.AddLoop("first-loop");
        LoopNode second = graph.AddLoop("second-loop");
        using var control = graph.CreateControl();
        control.StartReadyRun(graph.Start.NodeName, "shared-loop-output");
        HeldFeedback firstFeedback = Assert.Single(graph.Start.Feedback, item => item.Packet.NodeName == first.NodeName);
        HeldFeedback secondFeedback = Assert.Single(graph.Start.Feedback, item => item.Packet.NodeName == second.NodeName);
        Assert.Same(firstFeedback.Source, secondFeedback.Source);
        Assert.Equal((1, 1), (ReadStep(first), ReadStep(second)));

        firstFeedback.Deliver();

        Assert.Equal((2, 1), (ReadStep(first), ReadStep(second)));
        secondFeedback.Deliver();
        Assert.Equal((2, 2), (ReadStep(first), ReadStep(second)));
    });

    [Fact]
    public Task FinalCleanupCannotRemoveARetryStartedOnCompletion() => WpfTestHost.Invoke(async () =>
    {
        const string serialNumber = "loop-completion-retry";
        using var graph = new LoopGraph();
        LoopNode loop = graph.AddLoop("completion-loop");
        loop.EndVal = 2;
        using var control = graph.CreateControl();
        var firstRun = await control.StartAsync(graph.Start.NodeName, serialNumber);
        Assert.True(firstRun.Started);
        Task<FlowEngineRun> restarting = RestartOnCompletionAsync();
        HeldFeedback first = Assert.Single(graph.Start.Feedback);

        first.Deliver();

        var retryRun = await restarting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(retryRun.Started);
        Assert.False(retryRun.Completion.IsCompleted);
        HeldFeedback retry = Assert.Single(graph.Start.Feedback, item => !ReferenceEquals(item, first));
        Assert.Equal(1, ReadStep(loop));
        retry.Deliver();
        var secondResult = await retryRun.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FlowStatus.Completed, secondResult.Status);
        Assert.NotEqual((await firstRun.Completion).ExecutionId, secondResult.ExecutionId);
        Assert.Null(graph.Start.GetCFC(serialNumber));

        async Task<FlowEngineRun> RestartOnCompletionAsync()
        {
            Assert.Equal(FlowStatus.Completed, (await firstRun.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            return await control.StartAsync(graph.Start.NodeName, serialNumber);
        }
    });

    [Fact]
    public void RetryCanEnterBeforeTheRetiredLoopReceivesTheStopSignal() => StaTest.Run(() =>
    {
        const string serialNumber = "loop-stop-overlap";
        using var graph = new LoopGraph();
        LoopNode loop = graph.AddLoop("stopped-loop");
        using var control = graph.CreateControl();
        var run = control.StartReadyRun(graph.Start.NodeName, serialNumber);
        HeldFeedback retired = Assert.Single(graph.Start.Feedback);
        graph.Start.BeforeTerminalTransfer = () => Assert.NotNull(graph.Start.TryStartRun(serialNumber));

        control.Stop();
        Assert.Equal(FlowStatus.Canceled, run.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult().Status);

        CVStartCFC active = Assert.IsType<CVStartCFC>(graph.Start.GetCFC(serialNumber));
        HeldFeedback retry = Assert.Single(graph.Start.Feedback, item => !ReferenceEquals(item, retired));
        retry.Deliver();
        Assert.Same(active.RuntimeResources, ReadOutput(loop).RuntimeResources);
        Assert.Equal(2, ReadStep(loop));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThreeArgumentFeedbackBindsToTheActualLoopSource(bool throughCopyingNode) => StaTest.Run(() =>
    {
        const string serialNumber = "legacy-loop-constructor";
        using var graph = new LoopGraph();
        LoopNode loop = graph.AddLoop("constructor-loop", throughCopyingNode);
        using var control = graph.CreateControl();
        var run = control.StartReadyRun(graph.Start.NodeName, serialNumber);
        CVStartCFC root = Assert.IsType<CVStartCFC>(graph.Start.GetCFC(serialNumber));
        Assert.Equal(!throughCopyingNode, root.Data.ContainsKey(loop.NodeName));
        var next = new CVLoopCFC(graph.Start, serialNumber, loop.NodeName);
        var duplicate = new CVLoopCFC(graph.Start, serialNumber, loop.NodeName);

        Deliver(next);
        Assert.Equal(2, ReadStep(loop));
        Deliver(duplicate);
        Assert.Equal(2, ReadStep(loop));
        Assert.False(run.Completion.IsCompleted);
        Deliver(new CVLoopCFC(graph.Start, serialNumber, loop.NodeName));
        Assert.Equal(FlowStatus.Completed, run.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult().Status);

        void Deliver(CVLoopCFC feedback)
        {
            graph.Start.DoLoopNextAction(feedback);
            Assert.Single(graph.Start.Feedback, item => ReferenceEquals(item.Packet, feedback)).Deliver();
        }
    });

    private static CVStartCFC ReadOutput(LoopNode loop) => Assert.IsType<CVStartCFC>(loop.GetAllOutputOptions().Single().Data);

    private static int ReadStep(LoopNode loop) => Assert.IsType<LoopDataInfo>(ReadOutput(loop).Data[loop.NodeName]).Step;

    private sealed record HeldFeedback(STNodeOption Source, CVLoopCFC Packet)
    {
        internal void Deliver() => Source.TransferData(Packet);
    }

    private sealed class HoldingStartNode() : BaseStartNode("Loop feedback test start")
    {
        internal List<HeldFeedback> Feedback { get; } = new();
        internal Action? BeforeTerminalTransfer { get; set; }

        public override void DoLoopTransferData(STNodeOption sender, CVLoopCFC next) => Feedback.Add(new(sender, next));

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

    private sealed class LoopGraph : IDisposable
    {
        private readonly CVNodeContainer container = new();
        internal HoldingStartNode Start { get; } = new();

        internal LoopGraph() => AddNode(Start);

        internal LoopNode AddLoop(string name, bool throughCopyingNode = false)
        {
            var loop = new LoopNode();
            var next = new LoopNextNode();
            var end = new CVEndNode();
            foreach (STNode node in new STNode[] { loop, next, end }) AddNode(node);
            loop.NodeName = next.NodeName = name;
            loop.EndVal = 3;
            STNodeOption source = Start.m_op_start;
            if (throughCopyingNode)
            {
                var join = new LogicalANDNode();
                AddNode(join);
                Connect(source, join.GetAllInputOptions().Single());
                source = join.GetAllOutputOptions().Single();
            }
            Connect(source, loop.GetAllInputOptions().Single(port => port.DataType == typeof(CVStartCFC)));
            Connect(loop.GetAllOutputOptions().Single(), next.GetAllInputOptions().Single());
            Connect(next.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC)), end.m_in_start);
            Connect(next.GetAllOutputOptions().Single(port => port.DataType == typeof(CVLoopCFC)),
                end.GetAllInputOptions().First(port => port.DataType == typeof(CVLoopCFC)));
            Connect(Start.GetAllOutputOptions().First(port => port.DataType == typeof(CVLoopCFC)),
                loop.GetAllInputOptions().Single(port => port.DataType == typeof(CVLoopCFC)));
            return loop;
        }

        internal FlowEngineControl CreateControl() => new(container, false, new FlowNodeManager()) { PersistResults = false };

        private void AddNode(STNode node)
        {
            node.Create();
            container.Nodes.Add(node);
        }

        private static void Connect(STNodeOption output, STNodeOption input) =>
            Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(input, false));

        public void Dispose() => container.Dispose();
    }
}
