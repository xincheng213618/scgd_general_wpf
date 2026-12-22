using Newtonsoft.Json;
using Spectrum.Configs;

namespace Spectrum.Tests;

public sealed class OpticalAutoConnectTests
{
    [Fact]
    public void LegacyPlaceholdersAreIgnoredUntilTheUserConfiguresAPort()
    {
        var config = JsonConvert.DeserializeObject<SpectrumConfig>("""
            {"ShutterConfig":{"SzComName":"COM1"},"FilterWheelConfig":{"SzComName":"COM1"}}
            """)!;
        var defaults = config.GetWindowPorts(0);
        Assert.Null(defaults.Shutter);
        Assert.Null(defaults.Wheel);

        config = RoundTrip(config);
        config.ShutterConfig.SzComName = "COM17";
        config.FilterWheelConfig.SzComName = "COM14";
        config.FilterWheelConfig.BaudRate = 19200;
        var ports = RoundTrip(config).GetWindowPorts(0);
        Assert.Equal(new OpticalPort("COM17", 9600), ports.Shutter);
        Assert.Equal(new OpticalPort("COM14", 19200), ports.Wheel);
    }

    [Fact]
    public void ExplicitCom1AndOptOutSurviveReload()
    {
        var config = new SpectrumConfig();
        config.ShutterConfig.AutoConnect = true;
        config.FilterWheelConfig.SzComName = "COM14";
        config.FilterWheelConfig.AutoConnect = false;
        var ports = RoundTrip(config).GetWindowPorts(0);
        Assert.Equal(new OpticalPort("COM1", 9600), ports.Shutter);
        Assert.Null(ports.Wheel);
    }

    [Theory]
    [InlineData("com14", "COM14", 0, false, false)]
    [InlineData("COM17", "COM14", 17, false, true)]
    [InlineData("COM17", "COM14", 14, true, false)]
    [InlineData(" ", "COM14", 0, false, true)]
    [InlineData("COM17", "COM0", 0, true, false)]
    [InlineData("COM17", "COM-1", 0, true, false)]
    public void InvalidAndConflictingPortsAreSkippedIndependently(
        string shutter, string wheel, int spectrometer, bool connectShutter, bool connectWheel)
    {
        var config = new SpectrumConfig();
        config.ShutterConfig.SzComName = shutter;
        config.FilterWheelConfig.SzComName = wheel;
        config.ShutterConfig.AutoConnect = config.FilterWheelConfig.AutoConnect = true;
        var ports = config.GetWindowPorts(spectrometer);
        Assert.Equal(connectShutter, ports.Shutter.HasValue);
        Assert.Equal(connectWheel, ports.Wheel.HasValue);
    }

    private static SpectrumConfig RoundTrip(SpectrumConfig config) =>
        JsonConvert.DeserializeObject<SpectrumConfig>(JsonConvert.SerializeObject(config))!;
}
