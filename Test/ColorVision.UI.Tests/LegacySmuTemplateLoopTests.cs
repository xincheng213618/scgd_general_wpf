using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.MQTT;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class LegacySmuTemplateLoopTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public Task FirstSampleUsesThePointCountReturnedByTheTemplate(bool previousOnePointTemplate, int pointCount) => WpfTestHost.Invoke(async () =>
    {
        TimeSpan deadline = TimeSpan.FromSeconds(5);
        using var graph = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var smu = new RemoteTemplateSmuNode();
        var next = new ObservedLoopNextNode();
        var end = new RuntimeTestEndNode();
        foreach (STNode node in new STNode[] { start, smu, next, end }) { node.Create(); graph.Nodes.Add(node); }
        smu.DeviceCode = "offline-template-loop-smu";
        smu.ModelName = "template-under-test";
        next.NodeName = smu.LoopName;
        Connect(start, smu, typeof(CVStartCFC));
        Connect(smu, next, typeof(CVStartCFC));
        Connect(next, end, typeof(CVStartCFC));
        Connect(start, smu, typeof(CVLoopCFC));
        Connect(next, end, typeof(CVLoopCFC));

        var requests = Channel.CreateUnbounded<MQActionEvent>();
        start.OnPublish = request => requests.Writer.TryWrite(request);
        var nodeEnds = Channel.CreateUnbounded<FlowEngineNodeEndEventArgs>();
        smu.nodeEndEvent += (_, args) => nodeEnds.Writer.TryWrite(args);
        var results = Channel.CreateUnbounded<FlowEngineEventArgs>();
        using var control = new FlowEngineControl(graph, false, new FlowNodeManager()) { PersistResults = false };
        control.Finished += (_, args) => results.Writer.TryWrite(args);
        Assert.Equal(5, smu.PreparedPointCount);

        if (previousOnePointTemplate)
        {
            const string previous = "template-previous-one-point";
            Assert.True(control.TryStartNode(start.NodeName, previous));
            Assert.Equal(1, (await ReplyToNextSample(previous, 1, 1)).Step);
            Assert.Equal(1, smu.PreparedPointCount);
            // Settle the first run even on the old implementation, which never reaches End for this response.
            if (start.GetCFC(previous) != null) control.StopNode(start.NodeName, previous);
            Assert.Equal(previous, (await results.Reader.ReadAsync().AsTask().WaitAsync(deadline)).SerialNumber);
        }

        const string serial = "template-actual-points";
        Assert.True(control.TryStartNode(start.NodeName, serial));
        for (int step = 1; step <= pointCount; step++)
        {
            LoopDataInfo visit = await ReplyToNextSample(serial, step, pointCount);
            Assert.Equal((step, step < pointCount), (visit.Step, visit.HasNext));
        }
        FlowEngineEventArgs completed = await results.Reader.ReadAsync().AsTask().WaitAsync(deadline);
        Assert.Equal((serial, StatusTypeEnum.Completed), (completed.SerialNumber, completed.Status));
        Assert.Equal(pointCount + (previousOnePointTemplate ? 1 : 0), start.PublishCount);

        async Task<LoopDataInfo> ReplyToNextSample(string expectedSerial, int step, int points)
        {
            MQActionEvent outbound = await requests.Reader.ReadAsync().AsTask().WaitAsync(deadline);
            CVMQTTRequest request = JsonConvert.DeserializeObject<CVMQTTRequest>(outbound.Message)!;
            Assert.Equal(expectedSerial, request.SerialNumber);
            Assert.Equal(step == 1 ? "ModelGetData" : "GetData", request.EventName);
            if (step > 1) Assert.Equal((double)step, Assert.IsType<JObject>(request.Data).Value<double>("MeasureValue"));
            var data = new JObject { ["MasterId"] = 100 + step, ["MasterResultType"] = 7, ["V"] = step, ["I"] = 1 };
            if (step == 1)
            {
                data["ResultData"] = new JObject { ["V"] = step, ["I"] = 1 };
                data["ScanRequestParam"] = JObject.FromObject(new
                {
                    Channel = SMUChannelType.B, IsSourceV = true, BeginValue = 1, EndValue = points, LimitValue = 1, Points = points,
                });
            }
            Assert.True(smu.DoServerStatusRecv(new CVBaseDataFlowResp
            {
                Code = 0, MsgID = request.MsgID, DeviceNodeCode = request.DeviceNodeCode, DeviceCode = request.DeviceCode,
                EventName = request.EventName, SerialNumber = request.SerialNumber, ZIndex = request.ZIndex,
                ReceivedTopic = smu.GetRecvTopic(), Data = data,
            }));
            (string sampleSerial, LoopDataInfo visit) = await next.Samples.Reader.ReadAsync().AsTask().WaitAsync(deadline);
            Assert.Equal(expectedSerial, sampleSerial);
            Assert.Equal(expectedSerial, (await nodeEnds.Reader.ReadAsync().AsTask().WaitAsync(deadline)).SerialNumber);
            return visit;
        }
    });

    private static void Connect(STNode source, STNode target, Type dataType) => Assert.Equal(ConnectionStatus.Connected,
        source.GetAllOutputOptions().First(port => port.DataType == dataType)
            .ConnectOption(target.GetAllInputOptions().First(port => port.DataType == dataType), false));

    private sealed class RemoteTemplateSmuNode : SMUModelNode
    {
        internal int PreparedPointCount => m_point_num;

        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => null!;
    }

    private sealed class ObservedLoopNextNode : LoopNextNode
    {
        internal Channel<(string SerialNumber, LoopDataInfo Visit)> Samples { get; } = Channel.CreateUnbounded<(string, LoopDataInfo)>();

        protected override bool OnInputDataTransfer(STNodeOption input, STNodeOptionEventArgs args)
        {
            bool accepted = base.OnInputDataTransfer(input, args);
            if (accepted && args.Data is CVStartCFC { IsRunning: true } sample && sample.Data.GetValueOrDefault(NodeName) is LoopDataInfo visit)
                Samples.Writer.TryWrite((sample.SerialNumber, visit));
            return accepted;
        }
    }
}
