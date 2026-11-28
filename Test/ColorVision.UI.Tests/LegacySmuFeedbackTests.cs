using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.MQTT;
using FlowEngineLib.Start;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class LegacySmuFeedbackTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public void ThreeArgumentFeedbackCannotAdvanceBeyondItsOriginalSmuSample() => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        var start = new SynchronousStartNode();
        var smu = new RemoteSmuNode();
        var consumer = new SampleConsumer(smu.LoopName);
        var end = new CVEndNode();
        foreach (STNode node in new STNode[] { start, smu, consumer, end }) { node.Create(); container.Nodes.Add(node); }
        smu.DeviceCode = "offline-legacy-feedback-smu";
        smu.BeginVal = 1;
        smu.EndVal = 3;
        smu.PointNum = 3;
        Connect(start.m_op_start, smu.GetAllInputOptions().Single(port => port.DataType == typeof(CVStartCFC)));
        Connect(start.GetAllOutputOptions().First(port => port.DataType == typeof(CVLoopCFC)),
            smu.GetAllInputOptions().Single(port => port.DataType == typeof(CVLoopCFC)));
        Connect(smu.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC)), consumer.Input);
        Connect(consumer.Output, end.m_in_start);
        using var control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };
        var completion = new TaskCompletionSource<StatusTypeEnum>(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Finished += (_, args) => completion.TrySetResult(args.Status);
        const string serial = "legacy-sample-feedback";

        Assert.True(control.TryStartNode(start.NodeName, serial));
        CVStartCFC root = Assert.IsType<CVStartCFC>(start.GetCFC(serial));
        Assert.False(root.Data.ContainsKey(smu.LoopName));
        CompleteSample(smu, Assert.Single(start.Requests), 1);
        Assert.Equal(1, ReadSampleStep(consumer, smu.LoopName));
        var first = new CVLoopCFC(start, serial, smu.LoopName);
        var delayed = new CVLoopCFC(start, serial, smu.LoopName);

        start.DoLoopNextAction(first);
        start.DoLoopNextAction(delayed);

        Assert.Equal(new[] { 1d, 2d }, start.Requests.Select(MeasureValue));
        CompleteSample(smu, start.Requests[1], 2);
        Assert.Equal(2, ReadSampleStep(consumer, smu.LoopName));
        start.DoLoopNextAction(new CVLoopCFC(start, serial, smu.LoopName));
        Assert.Equal(new[] { 1d, 2d, 3d }, start.Requests.Select(MeasureValue));
        CompleteSample(smu, start.Requests[2], 3);
        Assert.Equal(3, ReadSampleStep(consumer, smu.LoopName));
        Assert.Equal(StatusTypeEnum.Completed, completion.Task.WaitAsync(Deadline).GetAwaiter().GetResult());
    });

    private static int ReadSampleStep(SampleConsumer consumer, string loopName)
    {
        CVStartCFC sample = consumer.Samples.Reader.ReadAsync().AsTask().WaitAsync(Deadline).GetAwaiter().GetResult();
        return Assert.IsType<LoopDataInfo>(sample.Data[loopName]).Step;
    }

    private static double MeasureValue(CVMQTTRequest request) => Assert.IsType<JObject>(request.Data).Value<double>("MeasureValue");

    private static void CompleteSample(SMUNode smu, CVMQTTRequest request, int step) => Assert.True(smu.DoServerStatusRecv(new CVBaseDataFlowResp
    {
        Code = 0, MsgID = request.MsgID, DeviceNodeCode = request.DeviceNodeCode, DeviceCode = request.DeviceCode,
        EventName = request.EventName, SerialNumber = request.SerialNumber, ZIndex = request.ZIndex,
        ReceivedTopic = smu.GetRecvTopic(), Data = new JObject { ["V"] = step, ["I"] = 1, ["MasterId"] = 110 + step, ["MasterResultType"] = 7 },
    }));

    private static void Connect(STNodeOption output, STNodeOption input) => Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(input, false));

    private sealed class SynchronousStartNode() : BaseStartNode("Test SMU loop start")
    {
        internal List<CVMQTTRequest> Requests { get; } = new();

        public override void DoPublish(MQActionEvent action) => Requests.Add(JsonConvert.DeserializeObject<CVMQTTRequest>(action.Message)!);

        public override void DoLoopTransferData(STNodeOption sender, CVLoopCFC next) => sender.TransferData(next);
    }

    private sealed class RemoteSmuNode : SMUNode
    {
        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => null!;
    }

    private sealed class SampleConsumer(string loopName) : STNode
    {
        internal Channel<CVStartCFC> Samples { get; } = Channel.CreateUnbounded<CVStartCFC>();
        internal STNodeOption Input { get; private set; } = null!;
        internal STNodeOption Output { get; private set; } = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            Output = OutputOptions.Add("OUT", typeof(CVStartCFC), false);
            Input.DataTransfer += (_, args) =>
            {
                if (args.Data is not CVStartCFC action) return;
                if (action.IsRunning) Samples.Writer.TryWrite(action);
                if (!action.IsRunning || action.Data.GetValueOrDefault(loopName) is LoopDataInfo { HasNext: false }) Output.TransferData(action);
            };
        }
    }
}
