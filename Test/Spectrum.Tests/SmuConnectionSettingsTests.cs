using cvColorVision;
using ColorVision.Engine.Services.Devices.SMU.Local;
using Newtonsoft.Json;
using Spectrum.Configs;

namespace Spectrum.Tests;

public sealed class SmuConnectionSettingsTests
{
    [Fact]
    public void RemovedDriverNameIsInvalidAndMissingDriverUsesTheDefault()
    {
        Assert.Throws<JsonSerializationException>(() => JsonConvert.DeserializeObject<SmuConfig>("""{"DevType":"VictualPss"}"""));

        var defaults = JsonConvert.DeserializeObject<SmuConfig>("{}");
        Assert.NotNull(defaults);
        Assert.Equal(Pss_Type.Keithley_2400, defaults.DevType);
    }

    [Fact]
    public void RemovedDriverNumberRemainsUndefinedAndCannotConnect()
    {
        var settings = JsonConvert.DeserializeObject<SmuConfig>("""{"DevType":4,"DevName":"COM3"}""");
        Assert.NotNull(settings);

        var type = settings.DevType;
        Assert.Equal(4, (int)type);
        Assert.False(Enum.IsDefined(type));
        Assert.False(PassSx.IsSupportedDeviceType(type));
        Assert.Throws<ArgumentException>(() => SmuConfig.ValidateConnectionSettings(type, false, "COM3", 9600, 0, 1));
        Assert.Throws<ArgumentException>(() => new LocalSmuConnection(false, "COM3", type, 0, false, true).Validate());
    }

    [Fact]
    public void OldInstrumentJsonKeepsTheConnectionSettingsAndIgnoresAutoConnect()
    {
        var settings = JsonConvert.DeserializeObject<SmuConfig>("""{"DevType":"Keithley_2600","IsNet":false,"DevName":"COM7","IsAutoStart":true}""");

        Assert.NotNull(settings);
        Assert.Equal(Pss_Type.Keithley_2600, settings.DevType);
        Assert.Equal("COM7", settings.DevName);
        Assert.False(settings.IsNet);
        Assert.DoesNotContain("\"IsAutoStart\"", JsonConvert.SerializeObject(settings));
        Assert.Equal("\"Keithley_2600\"", JsonConvert.SerializeObject(settings.DevType));
        Assert.Equal(9600, settings.BaudRate);
        Assert.Equal(1, settings.Nplc);
    }

    [Theory]
    [InlineData(Pss_Type.Keithley_2400, false, " com007 ", 57600, 0.01, "COM7")]
    [InlineData(Pss_Type.Keithley_2600, false, "COM256", 115200, 0.001, "COM256")]
    [InlineData(Pss_Type.Keithley_2400, true, " 192.168.100.100 ", 115200, 10, "192.168.100.100")]
    [InlineData(Pss_Type.Vxi11Protocol, true, "192.168.100.100", 9600, 1, "192.168.100.100")]
    public void MatchesMainProgramAddressAndSamplingRules(Pss_Type type, bool isNet, string address, int baudRate, double nplc, string expected)
    {
        Assert.Equal(expected, SmuConfig.ValidateConnectionSettings(type, isNet, address, baudRate, 0, nplc));
    }

    [Theory]
    [InlineData(Pss_Type.Keithley_2400, true, "GPIB0::24::INSTR", 9600, 0.01)]
    [InlineData(Pss_Type.Keithley_2400, false, "COM3", 115200, 0.01)]
    [InlineData(Pss_Type.Keithley_2400, false, "COM3", 9600, 0.001)]
    [InlineData(Pss_Type.Keithley_2600, false, "COM257", 9600, 1)]
    [InlineData(Pss_Type.Vxi11Protocol, false, "COM3", 9600, 1)]
    public void RejectsConfigurationTheDriverCannotUse(Pss_Type type, bool isNet, string address, int baudRate, double nplc)
    {
        Assert.Throws<ArgumentException>(() => SmuConfig.ValidateConnectionSettings(type, isNet, address, baudRate, 0, nplc));
    }

    [Fact]
    public void AppliesMainProgramPointLimitsInVoltsAndMilliamps()
    {
        SmuConfig.ValidatePoint(Pss_Type.Keithley_2400, true, 25, 100);
        SmuConfig.ValidatePoint(Pss_Type.Keithley_2600, false, 1200, 5);

        Assert.Throws<ArgumentException>(() => SmuConfig.ValidatePoint(Pss_Type.Keithley_2400, true, 25, 101));
        Assert.Throws<ArgumentException>(() => SmuConfig.ValidatePoint(Pss_Type.Keithley_2600, false, 1200, 7));
    }
}
