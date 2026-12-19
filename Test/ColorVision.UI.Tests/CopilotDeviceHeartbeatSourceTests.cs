using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Types;
using MQTTnet;
using System.Globalization;

namespace ColorVision.UI.Tests;

public sealed class CopilotDeviceHeartbeatSourceTests
{
    [Theory]
    [InlineData(true, "Online", "yes", "true")]
    [InlineData(false, "Offline", "no", "false")]
    public void ExplicitBooleanAssignmentsRemainObservationsEvenWhenFalseEqualsTheInitialValue(
        bool alive, string status, string heartbeat, string runtime)
    {
        WpfTestHost.Invoke(() =>
        {
            var device = new CachedDevice("explicit");
            Assert.Null(device.ObservedIsAlive);
            device.IsAlive = alive;

            var item = Assert.Single(CopilotDeviceContextFactory.Capture(device).Items);

            Assert.Equal(alive, device.IsAlive);
            Assert.Equal((bool?)alive, device.ObservedIsAlive);
            Assert.Contains($"Device status: {status}", item.Content, StringComparison.Ordinal);
            Assert.Contains($"Heartbeat status: {heartbeat}", item.Content, StringComparison.Ordinal);
            Assert.Contains($"IsAlive: {runtime}", item.Content, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ALastSeenTimestampAloneDoesNotInventAnObservedOnlineOrOfflineBoolean()
    {
        WpfTestHost.Invoke(() =>
        {
            using var client = new MqttClientFactory().CreateMqttClient();
            using var service = new MQTTServiceBase(new MQTTControl(client)) { DeviceStatus = DeviceStatusType.OffLine };
            var device = new CachedDevice("timestamp", service);
            var timestamp = new DateTime(2026, 10, 27, 1, 0, 0, DateTimeKind.Utc);
            device.LastAliveTime = timestamp;

            var item = Assert.Single(CopilotDeviceContextFactory.Capture(device).Items);

            Assert.Null(device.ObservedIsAlive);
            Assert.Contains("Device status: Unknown", item.Content, StringComparison.Ordinal);
            Assert.Contains("Heartbeat status: unknown", item.Content, StringComparison.Ordinal);
            Assert.Contains("IsAlive: unknown", item.Content, StringComparison.Ordinal);
            Assert.Contains(timestamp.ToString("O", CultureInfo.InvariantCulture), item.Content, StringComparison.Ordinal);
            Assert.Contains("OperationalStatus: OffLine", item.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("Device status: Offline", item.Content, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void FleetCountsAllKnownAndUnknownObservationsBeforeLimitingItsDisplayedDeviceRows()
    {
        WpfTestHost.Invoke(() =>
        {
            var devices = Enumerable.Range(0, 65).Select(index => new CachedDevice("Device" + index)).ToArray();
            devices[0].LastAliveTime = new DateTime(2026, 10, 27, 1, 0, 0, DateTimeKind.Utc);
            devices[63].IsAlive = true;
            devices[64].IsAlive = false;

            var item = Assert.Single(CopilotDeviceContextFactory.CaptureFleet(devices)!.Items);

            Assert.Contains("Registered devices: 65", item.Content, StringComparison.Ordinal);
            Assert.Contains("Online: 1", item.Content, StringComparison.Ordinal);
            Assert.Contains("Offline: 1", item.Content, StringComparison.Ordinal);
            Assert.Contains("Unknown: 63", item.Content, StringComparison.Ordinal);
        });
    }

    private sealed class CachedDevice : DeviceService
    {
        private readonly MQTTServiceBase? _cachedService;
        private readonly DeviceServiceConfig _config = new();

        public CachedDevice(string name, MQTTServiceBase? service = null)
        {
            Name = name;
            Code = "device-" + name;
            SysResourceModel = new() { Name = name, Code = Code, Type = (int)ServiceTypes.Motor };
            _cachedService = service;
        }

        public override object GetConfig() => _config;
        public override MQTTServiceBase? GetMQTTService() => _cachedService;
        public override CopilotBusinessContextBundle CaptureCopilotContext() => CopilotDeviceContextFactory.Capture(this);
    }
}
