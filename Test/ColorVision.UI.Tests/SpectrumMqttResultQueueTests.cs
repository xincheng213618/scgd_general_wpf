using ColorVision.Engine.Services.Devices.Spectrum;
using Newtonsoft.Json.Linq;

namespace ColorVision.UI.Tests;

public sealed class SpectrumMqttResultQueueTests
{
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
