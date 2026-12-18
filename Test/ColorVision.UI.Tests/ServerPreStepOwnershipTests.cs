using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.MQTT;
using FlowEngineLib.Node.Algorithm;
using FlowEngineLib.Node.OLED;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class ServerPreStepOwnershipTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ConversionUsesTheRetryPacketWhenTheRetiredResponseRestoresTheUpstreamCache(bool retryHasResult) => WpfTestHost.Invoke(async () =>
    {
        using var graph = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var producer = new RemoteProducer();
        var convert = new RemoteImageConvertNode();
        var end = new RuntimeTestEndNode();
        foreach (STNode node in new STNode[] { start, producer, convert, end }) { node.Create(); graph.Nodes.Add(node); }
        Connect(start, producer);
        Connect(producer, convert);
        Connect(convert, end);
        using var control = new FlowEngineControl(graph, false, new FlowNodeManager()) { PersistResults = false };
        var requests = Channel.CreateUnbounded<CVMQTTRequest>();
        start.OnPublish = request => requests.Writer.TryWrite(JsonConvert.DeserializeObject<CVMQTTRequest>(request.Message)!);
        const string serialNumber = "pre-step-same-serial";
        var run = await control.StartAsync(start.NodeName, serialNumber);
        Assert.True(run.Started);
        CVMQTTRequest first = await ReadRequest("Finish");
        producer.HeldResponseId = first.MsgID;
        Task<bool> firstReply = Task.Run(() => producer.Receive(first, new JObject
        {
            ["MasterId"] = 101, ["MasterResultType"] = 100, ["MasterValue"] = "retired-result",
        }));

        try
        {
            await producer.HeldResponseEntered.Task.WaitAsync(Deadline);
            control.Stop();
            Assert.Equal(FlowStatus.Canceled, (await run.Completion.WaitAsync(Deadline)).Status);
            var retryRun = await control.StartAsync(start.NodeName, serialNumber);
            Assert.True(retryRun.Started);
            CVMQTTRequest retry = await ReadRequest("Finish");
            Assert.NotEqual(first.MsgID, retry.MsgID);
            convert.RetryResources = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber)).RuntimeResources;
            JObject retryData = retryHasResult ? new JObject
            {
                ["MasterId"] = 202, ["MasterResultType"] = 200, ["MasterValue"] = "retry-result",
            } : new JObject();
            Assert.True(producer.Receive(retry, retryData));
            CVStartCFC packet = await convert.RetryInputEntered.Task.WaitAsync(Deadline);
            Assert.Equal(retryHasResult, packet.Data.ContainsKey("MasterId"));
            if (retryHasResult) Assert.Equal(202, packet.Data["MasterId"]);

            producer.ResumeResponse.TrySetResult();
            Assert.True(await firstReply.WaitAsync(Deadline));
            convert.ResumeInput.TrySetResult();

            CVMQTTRequest request = await ReadRequest("Image.Convert");
            var param = Assert.IsType<JObject>(request.Data);
            Assert.Equal(retryHasResult ? (202, 200, "retry-result") : (-1, -1, null),
                (param.Value<int>("MasterId"), param.Value<int>("MasterResultType"), param.Value<string>("MasterValue")));
        }
        finally
        {
            producer.ResumeResponse.TrySetResult();
            convert.ResumeInput.TrySetResult();
            await firstReply.WaitAsync(Deadline);
        }

        async Task<CVMQTTRequest> ReadRequest(string eventName)
        {
            CVMQTTRequest request = await requests.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            Assert.Equal((serialNumber, eventName), (request.SerialNumber, request.EventName));
            return request;
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CapturedEmptyHubInputDoesNotBorrowTheRetiredResponse(bool twoPortHub) => WpfTestHost.Invoke(async () =>
    {
        using var graph = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var image = new RemoteProducer();
        var roi = new RemoteProducer();
        CVBaseServerNode hub = twoPortHub ? new RemoteTwoPortHub() : new RemoteAlgorithmHub();
        var end = new RuntimeTestEndNode();
        foreach (STNode node in new STNode[] { start, image, roi, hub, end }) { node.Create(); graph.Nodes.Add(node); }
        Connect(start, image);
        Connect(start, roi);
        Connect(image, hub);
        Connect(roi, hub, targetInput: 1);
        Connect(hub, end);
        using var control = new FlowEngineControl(graph, false, new FlowNodeManager()) { PersistResults = false };
        var requests = Channel.CreateUnbounded<CVMQTTRequest>();
        start.OnPublish = request => requests.Writer.TryWrite(JsonConvert.DeserializeObject<CVMQTTRequest>(request.Message)!);
        const string serialNumber = "hub-empty-input-same-serial";
        var run = await control.StartAsync(start.NodeName, serialNumber);
        Assert.True(run.Started);
        var (firstImage, _) = await ReadInputs();
        image.HeldResponseId = firstImage.MsgID;
        Task<bool> retiredReply = Task.Run(() => image.Receive(firstImage, new JObject
        {
            ["MasterId"] = 101, ["MasterResultType"] = 100, ["MasterValue"] = "retired-image",
        }));

        try
        {
            await image.HeldResponseEntered.Task.WaitAsync(Deadline);
            control.Stop();
            Assert.Equal(FlowStatus.Canceled, (await run.Completion.WaitAsync(Deadline)).Status);
            var retryRun = await control.StartAsync(start.NodeName, serialNumber);
            Assert.True(retryRun.Started);
            (CVMQTTRequest retryImage, CVMQTTRequest retryRoi) = await ReadInputs();
            var imageDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            image.nodeEndEvent += (_, args) =>
            {
                if (args.RecvMsgId == retryImage.MsgID) imageDelivered.TrySetResult();
            };
            Assert.True(image.Receive(retryImage, new JObject()));
            await imageDelivered.Task.WaitAsync(Deadline);
            image.ResumeResponse.TrySetResult();
            Assert.True(await retiredReply.WaitAsync(Deadline));

            Assert.True(roi.Receive(retryRoi, new JObject { ["MasterId"] = 203, ["MasterResultType"] = 25 }));

            CVMQTTRequest command = await ReadRequest();
            Assert.Equal(hub.NodeID, command.DeviceNodeCode);
            JObject parameters = Assert.IsType<JObject>(command.Data);
            Assert.Equal((-1, -1, null, 203), (parameters.Value<int>("MasterId"), parameters.Value<int>("MasterResultType"),
                parameters.Value<string>("MasterValue"), parameters.Value<int>("POI_MasterId")));
        }
        finally
        {
            image.ResumeResponse.TrySetResult();
            await retiredReply.WaitAsync(Deadline);
        }

        async Task<(CVMQTTRequest Image, CVMQTTRequest Roi)> ReadInputs()
        {
            CVMQTTRequest first = await ReadRequest();
            CVMQTTRequest second = await ReadRequest();
            (CVMQTTRequest imageRequest, CVMQTTRequest roiRequest) = first.DeviceNodeCode == image.NodeID ? (first, second) : (second, first);
            Assert.Equal(image.NodeID, imageRequest.DeviceNodeCode);
            Assert.Equal(roi.NodeID, roiRequest.DeviceNodeCode);
            return (imageRequest, roiRequest);
        }

        async Task<CVMQTTRequest> ReadRequest()
        {
            CVMQTTRequest request = await requests.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            Assert.Equal(serialNumber, request.SerialNumber);
            return request;
        }
    });

    private static void Connect(STNode source, STNode target, int targetInput = 0) => Assert.Equal(ConnectionStatus.Connected,
        source.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC))
            .ConnectOption(target.GetAllInputOptions().Where(port => port.DataType == typeof(CVStartCFC)).ElementAt(targetInput), false));

    private sealed class RemoteProducer() : CVBaseServerNode("Result producer", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
    {
        internal string? HeldResponseId { get; set; }
        internal TaskCompletionSource HeldResponseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ResumeResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => null!;

        internal bool Receive(CVMQTTRequest request, JObject data) => DoServerStatusRecv(new CVBaseDataFlowResp
        {
            Code = 0, MsgID = request.MsgID, DeviceNodeCode = request.DeviceNodeCode, DeviceCode = request.DeviceCode,
            EventName = request.EventName, SerialNumber = request.SerialNumber, ZIndex = request.ZIndex,
            ReceivedTopic = GetRecvTopic(), Data = data,
        });

        protected override void OnServerResponse(CVServerResponse response, CVStartCFC action)
        {
            if (response.Id == HeldResponseId)
            {
                HeldResponseEntered.TrySetResult();
                ResumeResponse.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            }
            base.OnServerResponse(response, action);
        }
    }

    private sealed class RemoteAlgorithmHub : Algorithm2InNode
    {
        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => null!;
    }

    private sealed class RemoteTwoPortHub() : CVBaseServerNodeIn2Hub("Two-port hub", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
    {
        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => null!;

        protected override object getBaseEventData(CVStartCFC start)
        {
            var image = new AlgorithmPreStepParam();
            var roi = new AlgorithmPreStepParam();
            getPreStepParam(0, image);
            getPreStepParam(1, roi);
            return new { image.MasterId, image.MasterResultType, image.MasterValue, POI_MasterId = roi.MasterId };
        }
    }

    private sealed class RemoteImageConvertNode : AlgorithmImageConvertNode
    {
        internal FlowRuntimeResources? RetryResources { get; set; }
        internal TaskCompletionSource<CVStartCFC> RetryInputEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ResumeInput { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => null!;

        protected override bool OnInputDataTransfer(STNodeOption input, STNodeOptionEventArgs e)
        {
            if (e.Data is CVStartCFC { IsRunning: true } packet && ReferenceEquals(packet.RuntimeResources, RetryResources))
            {
                RetryInputEntered.TrySetResult(packet);
                ResumeInput.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            }
            return base.OnInputDataTransfer(input, e);
        }
    }
}
