using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Logical;
using FlowEngineLib.Repeat;
using ST.Library.UI.NodeEditor;
using System.Collections.Concurrent;
using Probe = ColorVision.UI.Tests.FlowRepeatRegionTests.ProbeNode;

namespace ColorVision.UI.Tests;

public sealed class AnyPathMergeNodeTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FirstInputWinsAndRetriesWithTheSameSerialAreIndependent(int first)
    {
        var merge = Create(new AnyPathMergeNode());
        var sink = Create(new Receiver());
        Connect(merge.GetAllOutputOptions()[0], sink.Input);
        var ports = merge.GetAllInputOptions();
        var original = new CVStartCFC("same");
        var retry = new CVStartCFC("same");
        using var oldResources = original.RuntimeResources;
        using var newResources = retry.RuntimeResources;

        ports[first].ReceiveData(original);
        Assert.Same(original, Assert.Single(sink.Received));
        ports[1 - first].ReceiveData(new CVStartCFC(original));
        ports[first].ReceiveData(original);
        ports[1 - first].ReceiveData(retry);
        ports[first].ReceiveData(new CVStartCFC(original));
        ports[first].ReceiveData(new CVStartCFC(retry));
        Assert.Equal(new[] { original, retry }, sink.Received);
    }

    [Fact]
    public void TimerWiredToBothInputsDeliversOneRunAndOneCompletionToEnd()
    {
        using var start = Create(new RuntimeTestStartNode());
        var timer = Create(new FlowEngineLib.simulator.Timer { Time = 0 });
        var merge = Create(new AnyPathMergeNode());
        var end = Create(new RuntimeTestEndNode());
        Connect(start.m_op_start, timer.GetAllInputOptions()[0]);
        foreach (var input in merge.GetAllInputOptions()) Connect(timer.GetAllOutputOptions()[0], input);
        Connect(merge.GetAllOutputOptions()[0], end.m_in_start);
        int deliveries = 0;
        end.m_in_start.DataTransfer += (_, e) =>
        {
            if (e.Data is CVStartCFC) deliveries++;
        };
        var run = new CVStartCFC("same-output");
        using var resources = run.RuntimeResources;
        Assert.True(start.TryDispatch(run, CancellationToken.None));
        Assert.Equal(FlowStatus.Completed, run.FinishedStatus);
        Assert.Equal(1, end.RunningCount);
        Assert.Equal(2, deliveries);
    }

    [Fact]
    public void ConcurrentCopiesAndReentrantDeliveriesProduceOneOutput()
    {
        var merge = Create(new AnyPathMergeNode());
        var sink = Create(new Receiver());
        Connect(merge.GetAllOutputOptions()[0], sink.Input);
        var ports = merge.GetAllInputOptions();
        sink.Input.DataTransfer += (_, e) =>
        {
            if (e.Data is CVStartCFC action && sink.Received.Count == 1)
                ports[1].ReceiveData(new CVStartCFC(action));
        };
        for (int iteration = 0; iteration < 32; iteration++)
        {
            var a = new CVStartCFC("parallel");
            using var resources = a.RuntimeResources;
            var b = new CVStartCFC(a);
            Parallel.Invoke(() => ports[0].ReceiveData(a), () => ports[1].ReceiveData(b));
            Assert.True(sink.Received.TryDequeue(out var winner));
            Assert.True(ReferenceEquals(winner, a) || ReferenceEquals(winner, b));
            Assert.Empty(sink.Received);
        }
    }

    [Fact]
    public void LegacyLoopAdvancesOncePerVisitAndRejectsLateCopies()
    {
        var merge = Create(new AnyPathMergeNode());
        var sink = Create(new Receiver());
        Connect(merge.GetAllOutputOptions()[0], sink.Input);
        var ports = merge.GetAllInputOptions();
        var run = new CVStartCFC("loop");
        using var resources = run.RuntimeResources;
        run.Data["loop"] = new LoopDataInfo(1, true);
        var second = new CVStartCFC(run);
        second.Data["loop"] = new LoopDataInfo(2, false);
        ports[0].ReceiveData(run);
        ports[1].ReceiveData(new CVStartCFC(run));
        ports[1].ReceiveData(second);
        ports[0].ReceiveData(new CVStartCFC(run));
        ports[0].ReceiveData(new CVStartCFC(second));
        Assert.Equal(new[] { run, second }, sink.Received);
    }

    [Theory]
    [InlineData(FlowStatus.Failed)]
    [InlineData(FlowStatus.Canceled)]
    [InlineData(FlowStatus.OverTime)]
    public void PauseResumeAndStopReachDownstreamWhileRetiredResultsAreIgnored(FlowStatus status)
    {
        var merge = Create(new AnyPathMergeNode());
        var sink = Create(new Receiver());
        Connect(merge.GetAllOutputOptions()[0], sink.Input);
        var ports = merge.GetAllInputOptions();
        var run = new CVStartCFC("commands");
        using var resources = run.RuntimeResources;
        var pause = new CVStartCFC(run) { FlowStatus = FlowStatus.Paused };
        var resume = new CVStartCFC(run);
        var stop = new CVStartCFC(run) { FlowStatus = status };
        ports[0].ReceiveData(run);
        ports[0].ReceiveData(pause);
        ports[1].ReceiveData(resume);
        ports[0].ReceiveData(new CVStartCFC(resume));
        ports[1].ReceiveData(stop);
        var retired = new CVStartCFC("retired");
        retired.RuntimeResources.Dispose();
        ports[0].ReceiveData(retired);
        Assert.Equal(new[] { run, pause, resume, stop }, sink.Received);
    }

    [Fact]
    public void RepeatRegionKeepsTheFirstResultPerRoundAndFinishesOnce()
    {
        var entry = Create(new Probe());
        var a = Create(new Probe { Manual = true });
        var b = Create(new Probe { Manual = true });
        var merge = Create(new AnyPathMergeNode());
        var last = Create(new Probe());
        var sink = Create(new Receiver());
        Connect(entry.Output, a.Input);
        Connect(entry.Output, b.Input);
        Connect(a.Output, merge.GetAllInputOptions()[0]);
        Connect(b.Output, merge.GetAllInputOptions()[1]);
        Connect(merge.GetAllOutputOptions()[0], last.Input);
        Connect(last.Output, sink.Input);
        CVCommonNode[] members = [entry, a, b, merge, last];
        string id = Guid.NewGuid().ToString();
        foreach (var node in members) node.SetRepeatRegion(id, 3, members.Length);
        Assert.True(FlowRepeatRegion.TryValidate(members, out var error), error);

        var run = new CVStartCFC("repeat");
        using var resources = run.RuntimeResources;
        run.Data["value"] = 0;
        entry.Input.ReceiveData(run);
        for (int round = 1; round <= 3; round++)
        {
            var (first, other) = round == 2 ? (a, b) : (b, a);
            var winner = first.Pending.Dequeue();
            winner.Data["value"] = round;
            first.Output.TransferData(winner);
            winner.Data["value"] = -1;
            other.Output.TransferData(other.Pending.Dequeue());
            Assert.Equal(round, last.Count);
        }
        Assert.Equal(new[] { 1, 2, 3 }, last.Inputs);
        Assert.Single(sink.Received);
    }

    private static T Create<T>(T node) where T : STNode
    {
        node.Create();
        return node;
    }

    private static void Connect(STNodeOption output, STNodeOption input)
        => Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(input, false));

    private sealed class Receiver : STNode
    {
        public STNodeOption Input { get; private set; } = STNodeOption.Empty;
        public ConcurrentQueue<CVStartCFC> Received { get; } = new();

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            Input.DataTransfer += (_, e) =>
            {
                if (e.Data is CVStartCFC action) Received.Enqueue(action);
            };
        }
    }
}
