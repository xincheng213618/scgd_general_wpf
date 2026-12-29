using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services.Devices.Spectrum;
using MQTTnet;
using Newtonsoft.Json.Linq;
using System.Reflection;

namespace ColorVision.UI.Tests;

public sealed class SpectrumMqttResultQueueTests
{
    [Fact]
    public Task InitAutoDarkSendsLocalTableSettingsInsteadOfOldSharedValues() => WpfTestHost.Invoke(async () =>
    {
        var previous = ConfigService.Instance;
        var transport = DispatchProxy.Create<IMqttClient, SpectrumNdSelectionTests.CalibrationMqttClient>();
        var client = (SpectrumNdSelectionTests.CalibrationMqttClient)(object)transport;
        var control = new MQTTControl(transport);
        var deadline = TimeSpan.FromSeconds(5);
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            using var device = new DeviceSpectrum(new()
            {
                Id = -2, Code = "spectrum-dark-test", Value = """{"SelfAdaptionInitDark":{"StepCount":999}}"""
            });
            device.DisplayConfig.UseLocalSpectrum = false;
            device.DService.MQTTControl = control;
            device.DService.SendTopic = "test/spectrum/dark";
            var settings = device.DisplayConfig.SelfAdaptionInitDark;
            settings.BeginIntegralTime = 12.5f;
            settings.StepTime = 50;
            settings.StepCount = 4;
            settings.NumberOfAverage = 3;
            Assert.False(device.IsLocalSpectrumBackend);
            Assert.True(await control.Connect().WaitAsync(deadline));
            var record = device.DService.SelfAdaptionInitDark();
            var message = JObject.Parse(await client.Commands.Reader.ReadAsync().AsTask().WaitAsync(deadline));
            Assert.Equal("InitAutoDark", (string?)message["EventName"]);
            Assert.True(JToken.DeepEquals(JObject.FromObject(new
            {
                BeginIntegralTime = 12.5f, NumberOfAverage = 3, StepTime = 50, StepCount = 4
            }), message["params"]));
            settings.StepCount = 9;
            Assert.True(JToken.DeepEquals(message["params"], JObject.FromObject(record.MsgSend)["params"]));
        }
        finally
        {
            TestEnvironment.SetConfig(previous);
            await control.DisconnectAsyncClient().WaitAsync(deadline);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualCurrentIsStoredInMilliampsRegardlessOfBackend(bool local)
    {
        var settings = JObject.Parse("""{"I":25}""").ToObject<DisplaySpectrumConfig>()!;
        settings.UseLocalSpectrum = local;
        Assert.Equal(25, settings.I);
        settings.I = 1;
        settings.UseLocalSpectrum = !local;
        Assert.Equal(1, settings.ReadElectricalInputs().CurrentMilliamps);
        var saved = JObject.FromObject(settings);
        Assert.Equal(1, saved.Value<double>("I"));
        Assert.Null(saved["ManualCurrentInput"]);
        Assert.Equal(1, saved.ToObject<DisplaySpectrumConfig>()!.ManualCurrent);
    }

    [Fact]
    public void SmuReadingsExpireWithoutReplacingThePersistedManualInputs()
    {
        var settings = new DisplaySpectrumConfig { V = 8.25, I = .125 };
        bool sourceCurrent = true;
        settings.ApplySmuReadings(4.5, .75, () => sourceCurrent);
        Assert.Equal((4.5, .75), settings.ReadElectricalInputs());
        var restored = JObject.FromObject(settings).ToObject<DisplaySpectrumConfig>();
        Assert.NotNull(restored);
        Assert.Equal((8.25, .125), restored.ReadElectricalInputs());
        var editor = PropertyEditSession.Create(settings, PropertyEditorEditMode.Immediate);
        settings.ManualVoltage = 4;
        settings.ManualCurrent = .25;
        editor.Reset();
        Assert.Equal((8.25, .125), settings.ReadElectricalInputs());
        Assert.Equal((8.25, .125), (settings.ManualVoltage, settings.ManualCurrent));
        settings.ApplySmuReadings(4.5, .75, () => sourceCurrent);
        sourceCurrent = false;
        Assert.Equal((8.25, .125), settings.ReadElectricalInputs());
        settings.ApplySmuReadings(6, 2, () => true);
        settings.V = 2.5;
        Assert.Equal((2.5, .125), settings.ReadElectricalInputs());
    }
}
