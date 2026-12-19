using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Logical;
using ST.Library.UI.NodeEditor;
using System.Collections.Concurrent;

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
