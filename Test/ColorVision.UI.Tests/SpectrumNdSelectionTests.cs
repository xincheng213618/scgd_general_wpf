using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Messages;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using FlowEngineLib;
using FlowEngineLib.Base;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using MQTTnet;
using MQTTnet.Packets;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Threading;
using ColorVision.Engine.Services.Devices.Spectrum.Local;

namespace ColorVision.UI.Tests;

public sealed class SpectrumNdSelectionTests
{
    // Exercise the real registration, routing, shared wheel session and file commit without a spectrum SDK or MQTT.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task SpectrumNdNodeForwardsToLocalWheelAndCommitsCalibrationOnlyAfterConfirmedMove(bool localSpectrum, bool autoSwitchEnabled)
    {
        var managerField = typeof(ServiceManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? previousManager = null;
        TestScope? scope = null;
        DeviceSpectrum? spectrum = null;
        DeviceCfwPort? wheel = null;
        var native = new NdTransport();
        string directory = Path.Combine(Path.GetTempPath(), "spectrum-nd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string wave = Path.Combine(directory, "wave.dat"), first = Path.Combine(directory, "nd0.dat"), second = Path.Combine(directory, "nd1.dat");
        using (var writer = new BinaryWriter(File.Create(wave))) { writer.Write(24UL); writer.Write(380d); writer.Write(780d); }
        foreach (string path in new[] { first, second })
            using (var writer = new BinaryWriter(File.Create(path)))
            { writer.Write(56UL); writer.Write(4f); writer.Write(683); writer.Write(2UL); writer.Write(380d); writer.Write(780d); writer.Write(1d); writer.Write(1d); }
        try
        {
            WpfTestHost.Invoke(() =>
            {
                scope = new TestScope();
                previousManager = managerField.GetValue(null);
                var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
                manager.DeviceServices = [];
                managerField.SetValue(null, manager);
                wheel = new DeviceCfwPort(new SysResourceModel { Id = -2, Code = "ND.Local." + Guid.NewGuid(),
                    Value = JsonConvert.SerializeObject(new ConfigCfwPort { SzComName = "COM7800" }) }, new LocalCfwPortSession(native));
                spectrum = CreateSpectrum();
                spectrum.SpectrumBackend.SetPreference(localSpectrum);
                spectrum.Config.NDConfig.IsNDPort = autoSwitchEnabled;
                spectrum.Config.NDConfig.IsBingNDDevice = true;
                spectrum.Config.NDConfig.NDBindDeviceCode = wheel.Code;
                spectrum.Config.CalibrationGroups = [new() { GroupName = "ND0", NDHoleIndex = 0, WavelengthFile = wave, MaguideFile = first },
                    new() { GroupName = "ND1", NDHoleIndex = 1, WavelengthFile = wave, MaguideFile = second },
                    new() { GroupName = "ND64", WavelengthFile = wave, MaguideFile = first }];
                spectrum.Config.ActiveCalibrationGroupName = "ND0";
                spectrum.Config.WavelengthFile = wave;
                spectrum.Config.MaguideFile = first;
                manager.DeviceServices.Add(wheel);
                manager.DeviceServices.Add(spectrum);
                var node = new FWNode();
                node.Create();
                node.ModelType = FWModelType.Spectrum_FilterWheel;
                node.DeviceCode = spectrum.Code;
                Assert.False(node.RequiresRemoteService);
                wheel.DisplayConfig.UseLocalCfwPort = true;
                Assert.False(node.RequiresRemoteService);
            });

            async Task MoveAsync(int port)
            {
                var action = new CVStartCFC("spectrum-nd-forward");
                using var resources = action.RuntimeResources;
                using var execution = WpfTestHost.Invoke(() =>
                {
                    var node = new FWNode();
                    node.Create();
                    node.ModelType = FWModelType.Spectrum_FilterWheel;
                    node.DeviceCode = spectrum!.Code;
                    return Assert.IsType<LocalSpectrumNdFlowExecution>(FlowLocalExecution.CreateForNode(node,
                        new CVMQTTRequest { DeviceCode = spectrum.Code, EventName = "SetPort", Data = new FWData(port) }));
                });
                execution.Bind(action);
                await Task.Run(execution.Execute);
                WpfTestHost.Invoke(() => Assert.Equal(port, ((JObject)execution.Complete(action)).Value<int>("Port")));
            }

            void AssertSelection(int port, string group, string magnitude) => WpfTestHost.Invoke(() =>
            {
                Assert.Equal(port, spectrum!.DisplayConfig.PortNum);
                Assert.Equal(group, spectrum.Config.ActiveCalibrationGroupName);
                Assert.Equal(magnitude, spectrum.Config.MaguideFile);
                Assert.Equal(wave, spectrum.Config.WavelengthFile);
            });

            await MoveAsync(1);
            Assert.Equal(1, native.Opens);
            Assert.Equal(1, native.Port);
            AssertSelection(1, "ND1", second);

            native.WrongRead = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => MoveAsync(0));
            AssertSelection(1, "ND1", second);

            native.WrongRead = false;
            if (!autoSwitchEnabled)
            {
                await MoveAsync(2);
                Assert.Equal(2, native.Port);
                AssertSelection(2, "ND1", second);
            }
            await MoveAsync(0);
            AssertSelection(0, "ND0", first);
        }
        finally
        {
            if (wheel != null) await wheel.LocalSession.ExecuteAsync("Close", LocalCfwPortConnection.From(wheel.Config));
            WpfTestHost.Invoke(() =>
            {
                spectrum?.Dispose(); wheel?.Dispose();
                managerField.SetValue(null, previousManager);
                scope?.Dispose();
            });
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }


    private sealed class NdTransport : ILocalCfwPortTransport
    {
        internal int Opens, Port;
        internal bool WrongRead;
        public void Open(LocalCfwPortConnection config) => Opens++;
        public void Close() { }
        public void SetPort(int port) => Port = port;
        public int ReadPort(int timeout) => WrongRead ? Port + 1 : Port;
    }

    [Fact]
    public void FilterWheelCommandRepliesRememberSuccessfulPositionsAndIgnoreFailures()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new TestScope();
            using var device = new DeviceCfwPort(new SysResourceModel { Id = -2, Code = "ND.Replies", Value = "{}" });
            device.DService.Dispose();
            using var mqtt = new RecordingFilterWheel(device.Config) { Device = device };
            device.DService = mqtt;
            var config = device.DisplayConfig;
            config.PortNum = 1;
            foreach (MsgRecordState state in new[] { MsgRecordState.Fail, MsgRecordState.Timeout, MsgRecordState.Success })
            {
                MsgRecord record = mqtt.SetPort(3);
                record.MsgRecordState = state;
                Assert.Equal(state == MsgRecordState.Success ? 3 : 1, config.PortNum);
            }
            MsgRecord read = mqtt.GetPort();
            read.MsgReturn = new MsgReturn { Data = JObject.FromObject(new { Port = 2 }) };
            read.MsgRecordState = MsgRecordState.Success;
            Assert.Equal(2, config.PortNum);
            Assert.Equal(2, JObject.Parse(File.ReadAllText(scope.ConfigPath))
                [typeof(DisplayConfigManager).FullName!]!["Object"]![device.Code]!.Value<int>("PortNum"));
            mqtt.Immediate = true;
            mqtt.SetPort(4);
            Assert.Equal(4, config.PortNum);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WheelReadbackUpdatesOnlyItsCurrentWheelAndOriginallyBoundSpectra(bool retireWheel)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new TestScope();
            scope.AddZeroBasedPhysicalWheel();
            var managerField = typeof(ServiceManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
            object? previousManager = managerField.GetValue(null);
            var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
            manager.DeviceServices = [];
            using var wheel = new DeviceCfwPort(new SysResourceModel { Id = -2, Code = "ND.LateReply", Value = "{\"SN\":\"PHY.CFW.TEST\"}" });
            using var original = CreateSpectrum();
            using var unchanged = CreateSpectrum();
            using var replacement = new DeviceSpectrum(new SysResourceModel
            {
                Code = original.Code,
                Value = JsonConvert.SerializeObject(original.Config),
            });
            foreach (var spectrum in new[] { original, unchanged, replacement })
            {
                spectrum.Config.NDConfig.NDBindDeviceCode = wheel.Code;
                spectrum.Config.NDConfig.IsBingNDDevice = true;
                spectrum.DisplayConfig.PortNum = 1;
            }
            wheel.DService.Dispose();
            using var mqtt = new RecordingFilterWheel(wheel.Config) { Device = wheel };
            wheel.DService = mqtt;
            mqtt.DeviceStatus = DeviceStatusType.Opened;
            wheel.DisplayConfig.PortNum = 1;
            bool databaseCurrent = true;
            wheel.SysResourceModel.Id = 81;
            wheel.ResultDatabaseEndpoint = new MySqlConnectedEndpoint(_ => databaseCurrent,
                () => throw new InvalidOperationException("Port readback must not open a database."));
            manager.DeviceServices = [wheel, original, unchanged];
            managerField.SetValue(null, manager);
            try
            {
                using var card = new DisplayCfwPort(wheel);
                typeof(DisplayCfwPort).GetMethod("GetPort_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(card, [card, new RoutedEventArgs()]);
                MsgRecord record = Assert.IsType<MsgRecord>(mqtt.LastRecord);

                manager.DeviceServices.Remove(original);
                manager.DeviceServices.Add(replacement);
                databaseCurrent = !retireWheel;
                record.MsgReturn = new MsgReturn { Data = new JObject { ["Port"] = 4 } };
                record.MsgRecordState = MsgRecordState.Success;
                Pump();

                Assert.Equal(retireWheel ? 1 : 4, wheel.DisplayConfig.PortNum);
                Assert.Equal(retireWheel ? 1 : 4, unchanged.DisplayConfig.PortNum);
                Assert.Equal(1, replacement.DisplayConfig.PortNum);
                Assert.Equal("ND1", unchanged.Config.ActiveCalibrationGroupName);
                Assert.Equal("ND1", replacement.Config.ActiveCalibrationGroupName);
            }
            finally { managerField.SetValue(null, previousManager); }
        });
    }

    [Fact]
    public void FilterWheelCalibrationReservationRejectsOtherCommandsAndReleasesAfterFailure()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new TestScope();
            using var mqtt = new RecordingFilterWheel(new ConfigCfwPort { Code = "ND.Reservation" });
            MsgRecord pending = mqtt.SetPort(1);
            Assert.Throws<InvalidOperationException>(() => mqtt.ReserveForCalibration());
            pending.MsgRecordState = MsgRecordState.Timeout;
            using var reserved = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task worker = Task.Run(() =>
            {
                using var reservation = mqtt.ReserveForCalibration();
                reserved.Set();
                release.Wait();
            });
            try
            {
                Assert.True(reserved.Wait(TimeSpan.FromSeconds(5)));
                Assert.Equal(MsgRecordState.Fail, mqtt.SetPort(4).MsgRecordState);
                Assert.Equal(MsgRecordState.Fail, mqtt.Clsoe().MsgRecordState);
                Assert.Equal(1, mqtt.Commands);
            }
            finally { release.Set(); worker.GetAwaiter().GetResult(); }
            mqtt.Immediate = true;
            Assert.Equal(MsgRecordState.Success, mqtt.SetPort(5).MsgRecordState);
            using var available = mqtt.ReserveForCalibration();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FilterWheelDarkControlChecksReadbackAndKeepsSharedWheelConnected(bool wrongReadback)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new TestScope();
            using var device = new DeviceCfwPort(new SysResourceModel { Id = -2, Code = "ND.DarkControl", Value = "{}" });
            device.DService.Dispose();
            using var mqtt = new PositionFilterWheel(device.Config) { WrongReadback = wrongReadback };
            device.DService = mqtt;
            mqtt.DeviceStatus = DeviceStatusType.Opened;
            var manager = ServiceManager.GetInstance();
            manager.DeviceServices.Add(device);
            try
            {
                using (var operation = new LocalSpectrumFilterWheel(new ShutterConfig { FilterWheelDeviceCode = device.Code }))
                {
                    if (wrongReadback) Assert.Throws<InvalidOperationException>(() => operation.SetTransmitting(false));
                    else
                    {
                        operation.SetTransmitting(false);
                        operation.SetTransmitting(true);
                        Assert.Equal(new[] { "SetPort:0", "GetPort", "SetPort:5", "GetPort" }, mqtt.Commands);
                        Assert.Equal(5, device.DisplayConfig.PortNum);
                    }
                }
                Assert.Equal(DeviceStatusType.Opened, mqtt.DeviceStatus);
                using var available = mqtt.ReserveForCalibration();
            }
            finally { manager.DeviceServices.Remove(device); }
        });
    }

    [Fact]
    public async Task ServiceFilterWheelCompletesSequentialCalibrationRepliesWhileDispatcherWaits()
    {
        IMqttClient transport = DispatchProxy.Create<IMqttClient, CalibrationMqttClient>();
        var client = (CalibrationMqttClient)(object)transport;
        var control = new MQTTControl(transport);
        var managerField = typeof(ServiceManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? previousManager = managerField.GetValue(null);
        TestScope? scope = null;
        DeviceCfwPort? device = null;
        List<int?> displayedPorts = [];
        try
        {
            Assert.True(await control.Connect());
            WpfTestHost.Invoke(() =>
            {
                scope = new TestScope();
                scope.AddZeroBasedPhysicalWheel();
                var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
                manager.DeviceServices = [];
                managerField.SetValue(null, manager);
                device = new DeviceCfwPort(new SysResourceModel { Id = -2, Code = "ND.ServiceCalibration", Value = "{}" });
                device.DService.Dispose();
                device.Config.SzComName = "COM9052";
                device.Config.SendTopic = "test/cfw/cmd";
                device.Config.SubscribeTopic = "test/cfw/status";
                device.DisplayConfig.UseLocalCfwPort = false;
                device.DService = new MQTTCfwPort(device.Config, control) { Device = device };
                device.DisplayConfig.PortNum = 5;
                device.DisplayConfig.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(DisplayCfwPortConfig.PortNum))
                        displayedPorts.Add(device.DisplayConfig.PortNum);
                };
                manager.DeviceServices.Add(device);
            });

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task replies = Task.Run(async () =>
            {
                (string Operation, int Port)[] expectedReplies = [("Open", -1), ("SetPort", 3), ("GetPort", 0)];
                foreach (var expected in expectedReplies)
                {
                    string payload = await client.Commands.Reader.ReadAsync(cancellation.Token);
                    Assert.DoesNotContain(nameof(MsgSend.CompleteWithoutDispatcher), payload);
                    MsgSend command = JsonConvert.DeserializeObject<MsgSend>(payload)!;
                    Assert.Equal(expected.Operation, command.EventName);
                    if (command.EventName == "SetPort")
                        Assert.Equal(0, ((JObject)command.Params).Value<int>("PortNum"));
                    await client.ReplyAsync(device!.Config.SubscribeTopic, new MsgReturn
                    {
                        MsgID = command.MsgID, EventName = command.EventName, DeviceCode = command.DeviceCode,
                        Code = 0, Data = new JObject { ["Port"] = expected.Port },
                    });
                }
            });

            using var finished = new ManualResetEventSlim();
            Task? calibration = null;
            bool completedWhileUiWaited = WpfTestHost.Invoke(() =>
            {
                calibration = Task.Run(() =>
                {
                    try
                    {
                        using (var wheel = new LocalSpectrumFilterWheel(new ShutterConfig
                        { FilterWheelDeviceCode = device!.Code, UseFilterWheel = true, MeasurementPort = 5, DarkPort = 0 }))
                            wheel.SetTransmitting(false);
                        using var available = device!.DService.ReserveForCalibration();
                    }
                    finally { finished.Set(); }
                });
                return finished.Wait(TimeSpan.FromSeconds(5));
            });

            await Task.WhenAll(replies, calibration!).WaitAsync(cancellation.Token);
            Assert.True(completedWhileUiWaited);
            await WpfTestHost.Invoke(async () => await Dispatcher.Yield(DispatcherPriority.Background));
            Assert.Equal(new int?[] { 0 }, displayedPorts);
            Assert.Equal(DeviceStatusType.Opened, device!.DService.DeviceStatus);
        }
        finally
        {
            await control.DisconnectAsyncClient();
            WpfTestHost.Invoke(() =>
            {
                device?.Dispose();
                managerField.SetValue(null, previousManager);
                scope?.Dispose();
            });
        }
    }

    [Theory]
    [InlineData(DeviceStatusType.Opened, false)]
    [InlineData(DeviceStatusType.Free, true)]
    [InlineData(DeviceStatusType.LiveOpened, true)]
    [InlineData(DeviceStatusType.Closed, false)]
    public async Task BoundNdUsesConfirmedServiceConnectionOrOpensLocally(DeviceStatusType serviceStatus, bool openedByClient)
    {
        IMqttClient transport = DispatchProxy.Create<IMqttClient, CalibrationMqttClient>();
        var client = (CalibrationMqttClient)(object)transport;
        var control = new MQTTControl(transport);
        var managerField = typeof(ServiceManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? previousManager = managerField.GetValue(null);
        TestScope? scope = null;
        DeviceSpectrum? spectrum = null;
        DeviceCfwPort? wheel = null;
        var serial = new NdTransport { Port = 3 };
        bool serviceOwnsWheel = serviceStatus != DeviceStatusType.Closed;
        try
        {
            Assert.True(await control.Connect());
            var optics = WpfTestHost.Invoke(() =>
            {
                scope = new TestScope();
                var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
                managerField.SetValue(null, manager);
                wheel = new DeviceCfwPort(new SysResourceModel { Id = -2, Code = "ND.BoundServiceWheel", Value = "{}" },
                    new LocalCfwPortSession(serial));
                wheel.DService.Dispose();
                wheel.Config.SzComName = "COM9053";
                wheel.Config.Ports = 12;
                wheel.DisplayConfig.WheelCount = 2;
                wheel.Config.SendTopic = "test/nd/cmd";
                wheel.Config.SubscribeTopic = "test/nd/status";
                wheel.DisplayConfig.UseLocalCfwPort = false;
                wheel.DService = new MQTTCfwPort(wheel.Config, control) { Device = wheel };
                if (openedByClient)
                {
                    wheel.CfwBackend.Begin(false, "Open", wheel.Config.SzComName);
                    wheel.CfwBackend.End(false);
                }
                wheel.DService.DeviceStatus = serviceStatus;
                spectrum = CreateSpectrum();
                spectrum.Config.NDConfig.IsNDPort = false;
                spectrum.Config.NDConfig.IsBingNDDevice = true;
                spectrum.Config.NDConfig.NDBindDeviceCode = wheel.Code;
                manager.DeviceServices = [spectrum, wheel];
                return LocalSpectrumOpticalScope.Capture(spectrum, spectrum.Config, includeShutter: false);
            });

            Assert.Equal(!serviceOwnsWheel, optics.Nd!.UsesLocal);
            if (serviceOwnsWheel) Assert.NotNull(optics.Nd.RemoteRoute);
            else Assert.Null(optics.Nd.RemoteRoute);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task replies = serviceOwnsWheel ? ReplyToCommandsAsync(cancellation.Token) : Task.CompletedTask;
            Task operation = Task.Run(() =>
            {
                using var nd = new LocalSpectrumNd().Acquire(optics.Configuration.NDConfig, optics);
                Assert.Equal(3, nd.GetPort());
                Assert.Equal(4, nd.SetPort(4));
                Assert.Equal(8, nd.SetPort(8));
                Assert.Equal(4, nd.RestorePort(4));
                if (serviceOwnsWheel)
                {
                    Assert.Throws<InvalidOperationException>(() => nd.GetPort());
                    Assert.Throws<InvalidOperationException>(() => nd.SetPort(5));
                }
            });
            await Task.WhenAll(replies, operation).WaitAsync(cancellation.Token);
            Assert.Equal(serviceOwnsWheel ? 0 : 1, serial.Opens);
            Assert.Equal(serviceOwnsWheel ? 3 : 4, serial.Port);
            WpfTestHost.Invoke(() =>
            {
                Pump();
                Assert.Equal(4, wheel!.RecentPositions.First);
                Assert.Equal(8, wheel.RecentPositions.Second);
                Assert.Null(wheel.DisplayConfig.PortNum);
            });
            Assert.False(client.Commands.Reader.TryRead(out _));
        }
        finally
        {
            await control.DisconnectAsyncClient();
            WpfTestHost.Invoke(() =>
            {
                spectrum?.Dispose();
                wheel?.Dispose();
                managerField.SetValue(null, previousManager);
                scope?.Dispose();
            });
        }

        async Task ReplyToCommandsAsync(CancellationToken token)
        {
            (string Event, int? RequestedPort, int? ReplyPort)[] commands =
            [
                ("GetPort", null, 3),
                ("SetPort", 4, 2),
                ("GetPort", null, 4),
                ("SetPort", 8, 8),
                ("GetPort", null, 8),
                ("SetPort", 4, 4),
                ("GetPort", null, 4),
                ("GetPort", null, null),
                ("SetPort", 5, 5),
                ("GetPort", null, 4)
            ];
            foreach (var expected in commands)
            {
                var command = JsonConvert.DeserializeObject<MsgSend>(await client.Commands.Reader.ReadAsync(token))!;
                Assert.Equal(expected.Event, command.EventName);
                Assert.Equal(wheel!.Code, command.DeviceCode);
                if (expected.RequestedPort is int port)
                    Assert.Equal(port, ((JObject)command.Params).Value<int>("PortNum"));
                await client.ReplyAsync(wheel.Config.SubscribeTopic, new MsgReturn
                {
                    MsgID = command.MsgID, EventName = command.EventName, DeviceCode = command.DeviceCode, Code = 0,
                    Data = expected.ReplyPort is int position ? new JObject { ["Port"] = position } : new JObject()
                });
            }
        }
    }

    public class CalibrationMqttClient : MQTTControlTests.ClientProxy
    {
        private Func<MqttApplicationMessageReceivedEventArgs, Task>? _messageReceived;
        public Channel<string> Commands { get; } = Channel.CreateUnbounded<string>();

        public Task ReplyAsync(string topic, MsgReturn response) => ReplyAsync(topic, JsonConvert.SerializeObject(response));

        public Task ReplyAsync(string topic, string payload)
        {
            var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).Build();
            return _messageReceived!(new("cfw-test", message, new MqttPublishPacket(), (_, _) => Task.CompletedTask));
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case "add_ApplicationMessageReceivedAsync":
                    _messageReceived += (Func<MqttApplicationMessageReceivedEventArgs, Task>)args![0]!;
                    return null;
                case "PublishAsync":
                    Commands.Writer.TryWrite(Encoding.UTF8.GetString(((MqttApplicationMessage)args![0]!).Payload));
                    return Task.FromResult<MqttClientPublishResult>(null!);
                default:
                    return base.Invoke(targetMethod, args);
            }
        }
    }

    private sealed class PositionFilterWheel(ConfigCfwPort config) : MQTTCfwPort(config)
    {
        public List<string> Commands = [];
        public bool WrongReadback;
        private int position;
        internal override MsgRecord PublishAsyncClient(MsgSend msg, double timeout = 30000)
        {
            if (msg.EventName == "SetPort")
            {
                position = JObject.FromObject(msg.Params).Value<int>("PortNum");
                Commands.Add($"SetPort:{position}");
            }
            else Commands.Add(msg.EventName);
            return new MsgRecord { MsgSend = msg, MsgReturn = new MsgReturn { Data = JObject.FromObject(new { Port = WrongReadback ? position + 1 : position }) }, MsgRecordState = MsgRecordState.Success };
        }
    }

    private static DeviceSpectrum CreateSpectrum() => new(new SysResourceModel
    {
        Code = $"ND.Spectrum.{Guid.NewGuid():N}", Value = JsonConvert.SerializeObject(new ConfigSpectrum
        {
            ActiveCalibrationGroupName = "ND1", WavelengthFile = "nd1-wave.dat", MaguideFile = "nd1-magnitude.dat",
            CalibrationGroups = [new() { GroupName = "ND1", NDHoleIndex = 1, WavelengthFile = "nd1-wave.dat", MaguideFile = "nd1-magnitude.dat" },
                new() { GroupName = "ND2", NDHoleIndex = 2, WavelengthFile = "nd2-wave.dat", MaguideFile = "nd2-magnitude.dat" }]
        })
    });

    private static void Pump() => Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ShutterButtonsSendTheSamePhysicalIntentToBothBackends(bool local, bool reverseLocalShutter)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new TestScope();
            using var device = CreateSpectrum();
            device.SpectrumBackend.SetPreference(local);
            device.DisplayConfig.ReverseLocalShutter = reverseLocalShutter;
            device.DService.Dispose();
            using var mqtt = new RecordingSpectrum(device);
            device.DService = mqtt;

            MsgRecord dark = device.SetShutterTransmitting(false);
            MsgRecord light = device.SetShutterTransmitting(true);

            Assert.Equal("ShutterDoClose", dark.MsgSend.EventName);
            Assert.Equal("ShutterDoOpen", light.MsgSend.EventName);
            Assert.Equal(2, mqtt.Commands);
        });
    }

    [Fact]
    public void LocalShutterSnapshotUsesTheDisplaySettingWithoutChangingSharedConfiguration()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new TestScope();
            using var device = CreateSpectrum();
            device.Config.IsShutterEnable = true;
            string sharedConfiguration = JsonConvert.SerializeObject(device.Config);

            device.DisplayConfig.ReverseLocalShutter = false;
            var forward = device.SnapshotLocalOptics("ShutterDoClose");
            Assert.True(forward.IsShutterCurrent);
            device.DisplayConfig.ReverseLocalShutter = true;
            var reversed = device.SnapshotLocalOptics("ShutterDoOpen");

            Assert.False(forward.IsShutterCurrent);
            Assert.True(reversed.IsShutterCurrent);
            Assert.False(forward.Configuration.ShutterCfg.ReverseLocalShutter);
            Assert.True(reversed.Configuration.ShutterCfg.ReverseLocalShutter);
            Assert.False(device.Config.ShutterCfg.ReverseLocalShutter);
            Assert.Equal(sharedConfiguration, JsonConvert.SerializeObject(device.Config));
        });
    }

    private sealed class RecordingSpectrum(DeviceSpectrum device) : MQTTSpectrum(device)
    {
        public int Commands;
        internal override MsgRecord PublishAsyncClient(MsgSend msg, double timeout = 30000)
        { Commands++; return new() { MsgSend = msg, MsgRecordState = MsgRecordState.Sended }; }
    }

    private sealed class RecordingFilterWheel(ConfigCfwPort config) : MQTTCfwPort(config)
    {
        public int Commands;
        public bool Immediate;
        public MsgRecord? LastRecord;
        internal override MsgRecord PublishAsyncClient(MsgSend msg, double timeout = 30000)
        { Commands++; return LastRecord = new() { MsgSend = msg, MsgRecordState = Immediate ? MsgRecordState.Success : MsgRecordState.Sended }; }
    }

    private sealed class TestScope : IDisposable
    {
        private readonly IConfigService previousConfig = ConfigService.Instance;
        private readonly SysResourceDao previousDao = SysResourceDao.Instance;
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"nd-selection-{Guid.NewGuid():N}");
        private readonly List<ResourceDictionary> dictionaries = [];
        private static readonly FieldInfo PhysicalManagerField = typeof(PhyCameraManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? previousPhysicalManager = PhysicalManagerField.GetValue(null);
        public string ConfigPath => Path.Combine(directory, "ColorVisionConfig.json");

        public TestScope()
        {
            Directory.CreateDirectory(directory);
            TestEnvironment.SetConfig(new ConfigHandler { ConfigFilePath = ConfigPath, IsAutoSave = false });
            SysResourceDao.Instance = new SysResourceDao(new LocalTemplateStore(Path.Combine(directory, "resources.db")), () => false);
            foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
            {
                var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                dictionaries.Add(dictionary);
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
            }
        }

        public void AddZeroBasedPhysicalWheel()
        {
            var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
            camera.SysResourceModel = new SysResourceModel { Code = "PHY.CFW.TEST" };
            camera.Config = new ConfigPhyCamera();
            camera.Config.FilterWheelConfig.HoleMapping = new(Enumerable.Range(0, 5)
                .Select(index => new HoleMap { HoleIndex = index, HoleName = $"ND{index}" }));
            var manager = (PhyCameraManager)RuntimeHelpers.GetUninitializedObject(typeof(PhyCameraManager));
            manager.PhyCameras = [camera];
            PhysicalManagerField.SetValue(null, manager);
        }

        public void Dispose()
        {
            SysResourceDao.Instance = previousDao;
            PhysicalManagerField.SetValue(null, previousPhysicalManager);
            TestEnvironment.SetConfig(previousConfig);
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }
}
