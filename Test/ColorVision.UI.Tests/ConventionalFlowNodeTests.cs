using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Logical;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public class ConventionalFlowNodeTests
{
    [Fact]
    public void StatusConditionTriggersOnlySelectedOutput()
    {
        FlowSourceNode source = new();
        ConditionBranchNode condition = new() { ExpectedStatus = FlowStatus.Failed };
        FlowSinkNode trueSink = new();
        FlowSinkNode falseSink = new();
        FlowSinkNode errorSink = new();
        Create(source, condition, trueSink, falseSink, errorSink);
        Connect(source.Output, condition.GetAllInputOptions()[0]);
        Connect(condition.GetAllOutputOptions()[0], trueSink.Input);
        Connect(condition.GetAllOutputOptions()[1], falseSink.Input);
        Connect(condition.GetAllOutputOptions()[2], errorSink.Input);
        int trueBaseline = trueSink.TransferCount;
        int falseBaseline = falseSink.TransferCount;
        int errorBaseline = errorSink.TransferCount;

        CVStartCFC failed = new("failed");
        failed.FlowStatus = FlowStatus.Failed;
        source.Send(failed);

        Assert.Equal(trueBaseline + 1, trueSink.TransferCount);
        Assert.Equal(falseBaseline, falseSink.TransferCount);
        Assert.Equal(errorBaseline, errorSink.TransferCount);
        Assert.Same(failed, trueSink.Received[^1]);

        CVStartCFC running = new("running");
        source.Send(running);

        Assert.Equal(trueBaseline + 1, trueSink.TransferCount);
        Assert.Equal(falseBaseline + 1, falseSink.TransferCount);
        Assert.Equal(errorBaseline, errorSink.TransferCount);
        Assert.Same(running, falseSink.Received[^1]);
    }

    private static void Create(params STNode[] nodes)
    {
        foreach (STNode node in nodes) node.Create();
    }

    private static void Connect(STNodeOption output, STNodeOption input)
    {
        Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(input, isOwnerOfOwner: false));
    }

    private sealed class FlowSourceNode : STNode
    {
        public STNodeOption Output { get; private set; } = STNodeOption.Empty;

        public void Send(CVStartCFC? data) => Output.TransferData(data);

        protected override void OnCreate()
        {
            base.OnCreate();
            Output = OutputOptions.Add("OUT", typeof(CVStartCFC), bSingle: false);
        }
    }

    private sealed class FlowSinkNode : STNode
    {
        public STNodeOption Input { get; private set; } = STNodeOption.Empty;
        public List<CVStartCFC?> Received { get; } = new();
        public int TransferCount { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), bSingle: true);
            Input.DataTransfer += (_, e) =>
            {
                TransferCount++;
                Received.Add(e.Status == ConnectionStatus.Connected ? e.TargetOption.Data as CVStartCFC : null);
            };
        }
    }
}
