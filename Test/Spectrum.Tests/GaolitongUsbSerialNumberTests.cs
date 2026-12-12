using Newtonsoft.Json;
using Spectrum.Configs;

namespace Spectrum.Tests;

public sealed class GaolitongUsbSerialNumberTests
{
    [Theory]
    [InlineData("  ")]
    [InlineData("GLT-048\0extra")]
    public void InvalidSerialNumberIsRejectedBeforeNativeMarshalling(string serialNumber)
    {
        Assert.Equal(cvColorVision.Spectrometer.GaolitongUsbSerialErrorCode,
            cvColorVision.Spectrometer.CM_Emission_InitGaolitongUsb(IntPtr.Zero, serialNumber));
    }

    [Fact]
    public void SerialNumberIsUsedOnlyInGaolitongUsbModeAndPersistsAcrossModeChanges()
    {
        var config = new SpectrumConfig { GaolitongUsbSerialNumber = "GLT-002" };
        var modeChanges = new List<bool>();
        config.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SpectrumConfig.IsGaolitongUsb))
                modeChanges.Add(config.IsGaolitongUsb);
        };

        Assert.False(config.IsGaolitongUsb);
        config.SpectrometerType = SpectrometerType.Gaolitong;
        config.IsComPort = true;
        config.IsComPort = false;
        config.SpectrometerType = SpectrometerType.LightModule;

        Assert.Equal(new[] { true, false, true, false }, modeChanges);
        string json = JsonConvert.SerializeObject(config);
        Assert.DoesNotContain(nameof(SpectrumConfig.IsGaolitongUsb), json);
        Assert.Equal("GLT-002", JsonConvert.DeserializeObject<SpectrumConfig>(json)!.GaolitongUsbSerialNumber);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"GaolitongUsbSerialNumber":null}""")]
    public void ExistingConfigurationHasNoSelectedUsbSerialNumber(string json)
    {
        Assert.Empty(JsonConvert.DeserializeObject<SpectrumConfig>(json)!.GaolitongUsbSerialNumber);
    }

    [Fact]
    public void DiscoveryOffersOnlyReportedNonblankSerialNumbers()
    {
        string[] choices = SpectrometerManager.ReadSerialNumberList("""{"number":3,"ID":["GLT-002"," ","GLT-001"]}""");

        Assert.Equal(new[] { "GLT-002", "GLT-001" }, choices);
    }
}
