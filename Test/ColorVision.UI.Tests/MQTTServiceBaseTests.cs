using ColorVision.Engine.Messages;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Motor;
using MQTTnet;
using MQTTnet.Packets;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Reflection;

namespace ColorVision.UI.Tests;

public class MQTTServiceBaseTests
{
    [Theory]
    [InlineData("{\"TotalTime\":20,\"MasterId\":-1,\"MasterResultType\":-1,\"MasterValue\":null}", null)]
    [InlineData("null", null)]
    [InlineData("{\"nPosition\":null}", null)]
    [InlineData("{\"nPosition\":12.5}", null)]
    [InlineData("{\"nPosition\":2147483648}", null)]
    [InlineData("{\"nPosition\":0}", 0)]
    [InlineData("{\"nPosition\":-42}", -42)]
    [InlineData("{\"nPosition\":199992}", 199992)]
    public async Task MotorPositionReplyCompletesWithValidatedReadback(string dataJson, int? position)
    {
        const int previousPosition = 123;
        IMqttClient client = DispatchProxy.Create<IMqttClient, MessageClientProxy>();
        var config = new ConfigMotor { SendTopic = "test/motor/cmd", SubscribeTopic = "test/motor/status", Position = previousPosition };
        using var service = new MQTTMotor(config, new MQTTControl(client)) { DeviceStatus = DeviceStatusType.Opened };
        var states = new List<MsgRecordState>();
        MsgRecord record = WpfTestHost.Invoke(() =>
        {
            MsgRecord pending = service.GetPosition();
            pending.MsgRecordStateChanged += (_, state) => states.Add(state);
            return pending;
        });

        await ((MessageClientProxy)(object)client).ReceiveAsync(service.SubscribeTopic, new MsgReturn
        {
            EventName = record.MsgSend.EventName,
            MsgID = record.MsgID,
            Code = 0,
            Message = "ok",
            Data = JToken.Parse(dataJson),
        });

        var expectedState = position.HasValue ? MsgRecordState.Success : MsgRecordState.Fail;
        Assert.Equal(expectedState, record.MsgRecordState);
        Assert.Equal(new[] { expectedState }, states);
        Assert.Equal(position ?? previousPosition, config.Position);
        Assert.Equal(DeviceStatusType.Opened, service.DeviceStatus);
        if (!position.HasValue)
            Assert.Contains("nPosition", record.MsgReturn.Message);
    }

    [Fact]
    public async Task MotorRepliesUpdateOnlyTheirPendingCommandOnASharedTopic()
    {
        const string topic = "test/shared/status";
        IMqttClient mqttClient = DispatchProxy.Create<IMqttClient, MessageClientProxy>();
        var client = (MessageClientProxy)(object)mqttClient;
        var transport = new MQTTControl(mqttClient);
        var configA = new ConfigMotor { Code = "A", SendTopic = "test/shared/cmd", SubscribeTopic = topic, Position = 10 };
        var configB = new ConfigMotor { Code = "B", SendTopic = "test/shared/cmd", SubscribeTopic = topic, Position = 20 };
        using var motorA = new MQTTMotor(configA, transport);
        using var motorB = new MQTTMotor(configB, transport);

        MsgRecord open = WpfTestHost.Invoke(motorA.Open);
        await client.ReceiveAsync(topic, new MsgReturn { MsgID = open.MsgID, DeviceCode = "B", EventName = "Open", Code = 0 });
        await client.ReceiveAsync(topic, new MsgReturn { MsgID = open.MsgID, DeviceCode = "A", EventName = "Close", Code = 0 });
        Assert.Equal(MsgRecordState.Sended, open.MsgRecordState);
        Assert.Equal(DeviceStatusType.Closed, motorA.DeviceStatus);

        await client.ReceiveAsync(topic, new MsgReturn { MsgID = open.MsgID, DeviceCode = "A", EventName = "Open", Code = 0 });
        Assert.Equal(MsgRecordState.Success, open.MsgRecordState);
        Assert.Equal(DeviceStatusType.Opened, motorA.DeviceStatus);
        Assert.Equal(DeviceStatusType.Closed, motorB.DeviceStatus);

        MsgRecord openB = WpfTestHost.Invoke(motorB.Open);
        await client.ReceiveAsync(topic, new MsgReturn { MsgID = openB.MsgID, DeviceCode = "B", EventName = "Open", Code = 0 });
        Assert.Equal(MsgRecordState.Success, openB.MsgRecordState);
        Assert.Equal(DeviceStatusType.Opened, motorB.DeviceStatus);

        MsgRecord positionA = WpfTestHost.Invoke(motorA.GetPosition);
        MsgRecord positionB = WpfTestHost.Invoke(motorB.GetPosition);
        await client.ReceiveAsync(topic, new MsgReturn { MsgID = positionA.MsgID, Code = 102 });
        Assert.Equal(MsgRecordState.Sended, positionA.MsgRecordState);
        await client.ReceiveAsync(topic, new MsgReturn { MsgID = positionA.MsgID, Code = 0, Data = new JObject { ["nPosition"] = 77 } });
        Assert.Equal(MsgRecordState.Success, positionA.MsgRecordState);
        Assert.Equal("A", positionA.MsgReturn.DeviceCode);
        Assert.Equal("GetPosition", positionA.MsgReturn.EventName);
        Assert.Equal(77, configA.Position);
        Assert.Equal(20, configB.Position);
        Assert.Equal(MsgRecordState.Sended, positionB.MsgRecordState);

        MsgRecord missingPositionCode = WpfTestHost.Invoke(motorA.GetPosition);
        await client.ReceiveAsync(topic, new JObject { ["MsgID"] = missingPositionCode.MsgID, ["DeviceCode"] = "A", ["data"] = new JObject { ["nPosition"] = 78 } });
        Assert.Equal(MsgRecordState.Fail, missingPositionCode.MsgRecordState);
        Assert.Contains("Code", missingPositionCode.MsgReturn.Message);
        Assert.Equal(77, configA.Position);
        Assert.Equal(DeviceStatusType.Opened, motorA.DeviceStatus);
        await client.ReceiveAsync(topic, new MsgReturn { MsgID = positionA.MsgID, DeviceCode = "A", EventName = "GetPosition", Code = 0, Data = new JObject { ["nPosition"] = 99 } });
        Assert.Equal(77, configA.Position);

        MsgRecord close = WpfTestHost.Invoke(motorA.Close);
        await client.ReceiveAsync(topic, new MsgReturn { MsgID = close.MsgID, DeviceCode = "A", EventName = "Close", Code = 0 });
        Assert.Equal(MsgRecordState.Success, close.MsgRecordState);
        Assert.Equal(DeviceStatusType.Closed, motorA.DeviceStatus);
        Assert.Equal(DeviceStatusType.Opened, motorB.DeviceStatus);

        MsgRecord missingOpenCode = WpfTestHost.Invoke(motorA.Open);
        await client.ReceiveAsync(topic, new JObject { ["MsgID"] = missingOpenCode.MsgID, ["EventName"] = "Open" });
        Assert.Equal(MsgRecordState.Fail, missingOpenCode.MsgRecordState);
        Assert.Equal(DeviceStatusType.Closed, motorA.DeviceStatus);
        await client.ReceiveAsync(topic, new MsgReturn { DeviceCode = "A", EventName = "Open", Code = 0 });
        Assert.Equal(DeviceStatusType.Closed, motorA.DeviceStatus);

        MsgRecord timedOutOpen = WpfTestHost.Invoke(() => motorA.PublishAsyncClient(new MsgSend { EventName = "Open" }, 50));
        Assert.Equal(MsgRecordState.Timeout, await timedOutOpen.LegacyNotificationCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        await client.ReceiveAsync(topic, new MsgReturn { MsgID = timedOutOpen.MsgID, DeviceCode = "A", EventName = "Open", Code = 0 });
        Assert.Equal(MsgRecordState.Timeout, timedOutOpen.MsgRecordState);
        Assert.Equal(DeviceStatusType.Closed, motorA.DeviceStatus);

        await client.ReceiveAsync(topic, new MsgReturn { MsgID = positionB.MsgID, DeviceCode = "B", EventName = "GetPosition", Code = 0, Data = new JObject { ["nPosition"] = 88 } });
        Assert.Equal(MsgRecordState.Success, positionB.MsgRecordState);
        Assert.Equal(88, configB.Position);
        Assert.Equal(77, configA.Position);
    }

    [Theory]
    [InlineData(0, MsgRecordState.Success)]
    [InlineData(500, MsgRecordState.Fail)]
    public async Task ProgressRemainsPendingUntilTheFirstTerminalResponse(int terminalCode, MsgRecordState terminalState)
    {
        var (service, client) = CreateService();
        using (service)
        {
            var notifications = new List<int>();
            service.MsgReturnReceived += message => notifications.Add(message.Code);
            var transitions = new List<MsgRecordState>();
            MsgRecord record = WpfTestHost.Invoke(() =>
            {
                MsgRecord pending = service.PublishAsyncClient(new MsgSend { EventName = "AutoFocus" });
                pending.MsgRecordStateChanged += (_, state) => transitions.Add(state);
                return pending;
            });

            await client.ReceiveAsync(service.SubscribeTopic, record.MsgID, 102);
            await client.ReceiveAsync(service.SubscribeTopic, record.MsgID, 102);

            Assert.Equal(MsgRecordState.Sended, record.MsgRecordState);
            Assert.Null(record.MsgReturn);
            Assert.Empty(transitions);

            await client.ReceiveAsync(service.SubscribeTopic, record.MsgID, terminalCode);
            await client.ReceiveAsync(service.SubscribeTopic, record.MsgID, 501);

            Assert.Equal(terminalState, record.MsgRecordState);
            Assert.Equal(terminalCode, Assert.IsType<MsgReturn>(record.MsgReturn).Code);
            Assert.Equal(new[] { terminalState }, transitions);
            Assert.Equal(new[] { 102, 102, terminalCode, 501 }, notifications);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminalNotificationsAllowDisposalOnAnotherThread(bool receiveResponse)
    {
        var (service, client) = CreateService();
        using (service)
        {
            using var disposalFinished = new ManualResetEventSlim();
            var notification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? disposal = null;
            var (record, outstanding) = WpfTestHost.Invoke(() =>
            {
                MsgRecord queued = service.PublishAsyncClient(new MsgSend { EventName = "GetData" });
                MsgRecord pending = service.PublishAsyncClient(new MsgSend { EventName = "GetData" }, receiveResponse ? 5000 : 100);
                pending.MsgRecordStateChanged += (_, _) =>
                {
                    disposal = Task.Run(() =>
                    {
                        service.Dispose();
                        disposalFinished.Set();
                    });
                    notification.SetResult(disposalFinished.Wait(TimeSpan.FromSeconds(2)));
                };
                return (pending, queued);
            });

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<MsgRecordState> waiting = ScheduledDeviceJobHelper.WaitForTerminalStateAsync(outstanding, Timeout.InfiniteTimeSpan, cancellation.Token);

            if (receiveResponse)
                await client.ReceiveAsync(service.SubscribeTopic, record.MsgID, 0);

            bool disposedDuringNotification = await notification.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await disposal!;
            Assert.True(disposedDuringNotification);
            Assert.Equal(receiveResponse ? MsgRecordState.Success : MsgRecordState.Timeout, record.MsgRecordState);
            Assert.Equal(MsgRecordState.Fail, await waiting);
        }
    }

    [Fact]
    public async Task DisposingPendingCommandSettlesSchedulerWithoutAResponse()
    {
        var (service, client) = CreateService();
        using (service)
        {
            var transitions = new List<MsgRecordState>();
            MsgRecord record = WpfTestHost.Invoke(() =>
            {
                MsgRecord pending = service.PublishAsyncClient(new MsgSend { EventName = "GetData" });
                pending.MsgRecordStateChanged += (_, _) => throw new InvalidOperationException("Faulting consumer.");
                pending.MsgRecordStateChanged += (_, state) => transitions.Add(state);
                return pending;
            });
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<MsgRecordState> waiting = ScheduledDeviceJobHelper.WaitForTerminalStateAsync(record, Timeout.InfiniteTimeSpan, cancellation.Token);
            Assert.False(waiting.IsCompleted);

            await Task.Run(service.Dispose);
            service.Dispose();
            await client.ReceiveAsync(service.SubscribeTopic, record.MsgID, 0);

            Assert.Equal(MsgRecordState.Fail, await waiting);
            Assert.Equal(new[] { MsgRecordState.Fail }, transitions);
            Assert.Equal(MsgRecordState.Fail, record.MsgRecordState);
            Assert.Equal(record.MsgID, record.MsgReturn.MsgID);
            Assert.Equal(-1, record.MsgReturn.Code);
            Assert.False(string.IsNullOrWhiteSpace(record.MsgReturn.Message));
            Assert.Equal(default, record.ReciveTime);
        }
    }

    private static (MQTTServiceBase Service, MessageClientProxy Client) CreateService()
    {
        IMqttClient client = DispatchProxy.Create<IMqttClient, MessageClientProxy>();
        var service = new MQTTServiceBase(new MQTTControl(client)) { SendTopic = "test/cmd", SubscribeTopic = "test/status" };
        return (service, (MessageClientProxy)(object)client);
    }

    public class MessageClientProxy : DispatchProxy
    {
        private Func<MqttApplicationMessageReceivedEventArgs, Task>? messageReceived;

        public Task ReceiveAsync(string topic, string messageId, int code) =>
            ReceiveAsync(topic, new MsgReturn { EventName = "AutoFocus", MsgID = messageId, Code = code });

        internal Task ReceiveAsync(string topic, MsgReturn reply) => ReceiveAsync(topic, JsonConvert.SerializeObject(reply));

        internal Task ReceiveAsync(string topic, JObject reply) => ReceiveAsync(topic, reply.ToString(Formatting.None));

        private Task ReceiveAsync(string topic, string payload)
        {
            var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).Build();
            return messageReceived!(new("test", message, new MqttPublishPacket(), (_, _) => Task.CompletedTask));
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case "add_ApplicationMessageReceivedAsync":
                    messageReceived += (Func<MqttApplicationMessageReceivedEventArgs, Task>)args![0]!;
                    return null;
                case "add_ConnectedAsync":
                case "add_DisconnectedAsync":
                    return null;
                case "get_IsConnected":
                    return false;
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }
}
