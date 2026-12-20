using ColorVision.Database;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Views;
using ColorVision.Engine.Services.RC;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.MQTT;
using FlowEngineLib.Node.SMU;
using MQTTnet;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Reflection;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class SmuFlowResultOwnershipTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FlowAndDeviceSubscriptionDisplayOnePointOrScan(bool scan) =>
        RunGraphAsync(() => scan ? new SMUSweepModelNode() : new SMUNode(), new Version(4, 0, 2, 115), async fixture =>
        {
            var directory = Directory.CreateTempSubdirectory("cv-smu-flow-");
            try
            {
                using var db = Open();
                db.CodeFirst.InitTables(typeof(SMUResultModel), typeof(SmuScanModel));
                int id = scan
                    ? db.Insertable(new SmuScanModel { DeviceCode = fixture.Owner.Code, VResult = "[2]", IResult = "[0.01]", CreateDate = DateTime.Now }).ExecuteReturnIdentity()
                    : db.Insertable(new SMUResultModel { DeviceCode = fixture.Owner.Code, VResult = 2, IResult = 10, CreateDate = DateTime.Now }).ExecuteReturnIdentity();
                var endpoint = new MySqlConnectedEndpoint(_ => true, Open);
                fixture.Owner.ResultDatabaseEndpoint = endpoint;
                var (request, completion) = await fixture.StartAsync("measure", endpoint);
                Assert.Equal(scan ? "Scan" : "GetData", request.EventName);
                Assert.False(fixture.Receive(request, Point(id), code: 102));
                Assert.False(fixture.Receive(request, Point(id), receivedTopic: "test/unrelated/status"));
                Assert.False(fixture.HasExtraResult);

                var client = (SpectrumNdSelectionTests.CalibrationMqttClient)fixture.Owner.DService.MQTTControl.MQTTClient;
                await client.ReplyAsync(fixture.Owner.Config.SubscribeTopic, JsonConvert.SerializeObject(new
                {
                    request.DeviceCode, request.EventName, request.MsgID, Code = 0, data = Point(id)
                }));
                var result = await fixture.ReadAsync();
                Assert.Equal(id, result.Id);
                Assert.Equal(2d, result.VList[0]);
                await fixture.CompleteAsync(request, completion, Point(id));
                Assert.False(fixture.Receive(request, Point(id)));
                Assert.False(fixture.HasExtraResult);

                SqlSugarClient Open() => new(new ConnectionConfig
                {
                    ConnectionString = $"Data Source={Path.Combine(directory.FullName, "smu.db")};Pooling=False",
                    DbType = DbType.Sqlite, InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
                });
            }
            finally
            {
                foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
                directory.Delete();
            }
        });

    [Fact]
    public Task InlineSweepUsesTheSubmittedParametersWithoutADatabase() =>
        RunGraphAsync(() => new SMUSweepNode(), new Version(4, 0, 2, 114), async fixture =>
        {
            var sweep = Assert.IsType<SMUSweepNode>(fixture.Node);
            sweep.Source = SourceType.Voltage_V;
            sweep.EndVal = 12;
            var (request, completion) = await fixture.StartAsync("inline");
            Assert.Equal("Scan", request.EventName);
            sweep.Source = SourceType.Current_I;
            sweep.EndVal = 31;

            await fixture.CompleteAsync(request, completion, new JObject
            {
                ["VList"] = new JArray(2, 3), ["IList"] = new JArray(.01, .02), ["ScanList"] = new JArray(2, 3),
            });
            ViewResultSMU result = await fixture.ReadAsync();
            Assert.Equal(-1, result.Id);
            Assert.True(result.IsSourceV);
            Assert.Equal(12f, result.LimitEnd);
            Assert.Equal(new double[] { 2, 3 }, result.VList);
        });

    private static JObject Point(int masterId) => new() { ["V"] = 2, ["I"] = 10, ["MasterId"] = masterId, ["MasterResultType"] = 200 };

    private static Task RunGraphAsync(Func<CVBaseServerNode> buildNode, Version serviceVersion, Func<Fixture, Task> run) => WpfTestHost.Invoke(async () =>
    {
        var transport = DispatchProxy.Create<IMqttClient, SpectrumNdSelectionTests.CalibrationMqttClient>();
        var control = new MQTTControl(transport);
        using var fixture = new Fixture(buildNode(), control);
        var devices = ServiceManager.GetInstance().DeviceServices;
        var registration = ServiceConfig.Instance.RegistrationCenterServiceInfo;
        string previousVersion = registration.FileVersion;
        Assert.True(await control.Connect().WaitAsync(Deadline));
        try
        {
            registration.FileVersion = serviceVersion.ToString();
            devices.Add(fixture.Owner);
            await run(fixture);
        }
        finally
        {
            devices.Remove(fixture.Owner);
            registration.FileVersion = previousVersion;
            await control.DisconnectAsyncClient().WaitAsync(Deadline);
        }
    });

    private sealed class Fixture : IDisposable
    {
        private readonly CVNodeContainer graph = new();
        private readonly FlowEngineControl engine;
        private readonly RuntimeTestStartNode start = new();
        private readonly Channel<ViewResultSMU> presented = Channel.CreateUnbounded<ViewResultSMU>();
        private MQActionEvent? sent;

        internal CVBaseServerNode Node { get; }
        internal DeviceSMU Owner { get; }
        internal bool HasExtraResult => presented.Reader.TryPeek(out _);

        internal Fixture(CVBaseServerNode node, MQTTControl control)
        {
            Node = node;
            var end = new RuntimeTestEndNode();
            foreach (STNode item in new STNode[] { start, node, end })
            {
                item.Create();
                graph.Nodes.Add(item);
            }

            string deviceCode = $"SMU.FLOW.TEST.{Guid.NewGuid():N}";
            node.DeviceCode = deviceCode;
            if (node is SMUSweepModelNode template) template.ModelName = "ServerTemplate";
            Owner = new DeviceSMU(new() { Id = 1, Code = deviceCode, Value = "{}" });
            Owner.DService.Dispose();
            Owner.Config.SendTopic = node.GetSendTopic();
            Owner.Config.SubscribeTopic = node.GetRecvTopic();
            Owner.DisplayConfig.UseLocalSmu = false;
            Owner.DService = new MQTTSMU(Owner, control);
            SmuMqttResultOwnershipTests.ObserveResults(Owner, presented.Writer);
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(node.GetAllInputOptions()[0], false));
            Assert.Equal(ConnectionStatus.Connected, node.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, false));
            engine = new FlowEngineControl(graph, false, new FlowNodeManager()) { PersistResults = false };
            start.OnPublish = action => sent = action;
        }

        internal async Task<(CVMQTTRequest Request, Task<FlowRunResult> Completion)> StartAsync(string serial,
            MySqlConnectedEndpoint? batchEndpoint = null)
        {
            sent = null;
            var run = await engine.StartAsync(start.NodeName, serial,
                initializeRuntimeResources: batchEndpoint == null ? null : new FlowMeasurementBatch(serial, 1, "offline", 0, batchEndpoint).Bind);
            Assert.True(run.Started);
            var published = Assert.IsType<MQActionEvent>(sent);
            Assert.Equal(Owner.Config.SendTopic, published.Topic);
            Assert.Contains(Owner.Config.SubscribeTopic, start.SubscribedTopics);
            return (JsonConvert.DeserializeObject<CVMQTTRequest>(published.Message)!, run.Completion);
        }

        internal bool Receive(CVMQTTRequest request, JObject data, int code = 0, string? receivedTopic = null) => Node.DoServerStatusRecv(new CVBaseDataFlowResp
        {
            Code = code, MsgID = request.MsgID, SerialNumber = request.SerialNumber, ServiceName = request.ServiceCode,
            DeviceNodeCode = Node.NodeID, DeviceCode = request.DeviceCode, EventName = request.EventName, Data = data,
            ZIndex = request.ZIndex, ReceivedTopic = receivedTopic ?? Owner.Config.SubscribeTopic,
        });

        internal async Task CompleteAsync(CVMQTTRequest request, Task<FlowRunResult> completion, JObject data)
        {
            Assert.True(Receive(request, data));
            var outcome = await completion.WaitAsync(Deadline);
            Assert.Equal((request.SerialNumber, FlowStatus.Completed), (outcome.SerialNumber, outcome.Status));
        }

        internal Task<ViewResultSMU> ReadAsync() => presented.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        public void Dispose()
        {
            Owner.Dispose();
            DisplayConfigManager.Instance.Configs.TryRemove(Owner.Code, out _);
            engine.Dispose();
            graph.Dispose();
        }
    }
}
