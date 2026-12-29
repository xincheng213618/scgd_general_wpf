using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Types;
using Newtonsoft.Json.Linq;

namespace Spectrum.Tests;

public sealed class SpectrumConfigurationDraftTests
{
    [Fact]
    public void AdaptiveDarkInputsPersistPerWorkstationDeviceWithoutChangingSharedCalibration()
    {
        var shared = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigSpectrum>("""
            {
              "SelfAdaptionInitDark": { "StepCount": 9, "BeginIntegralTime": 80 },
              "BeginIntegralTime": 27,
              "ActiveCalibrationGroupName": "ND16",
              "CalibrationGroups": [{ "GroupName": "ND16", "NDHoleIndex": 3 }],
              "NDConfig": { "NDBindDeviceCode": "Wheel-A", "LocalNDRates": { "3": 16 } },
              "SetEmissionSP100Config": { "dMeanThreshold": 57 }
            }
            """);
        var local = new DisplayConfigManager();
        var settings = local.GetDisplayConfig<DisplaySpectrumConfig>("SP-A").SelfAdaptionInitDark;
        settings.BeginIntegralTime = 125;
        settings.StepTime = 75;
        settings.StepCount = 12;
        settings.NumberOfAverage = 3;
        var restored = new DisplayConfigManager { Object = (JObject)local.Object.DeepClone() };
        var inputs = restored.GetDisplayConfig<DisplaySpectrumConfig>("SP-A").SelfAdaptionInitDark;
        Assert.Equal((125f, 75, 12, 3), (inputs.BeginIntegralTime, inputs.StepTime, inputs.StepCount, inputs.NumberOfAverage));
        var other = restored.GetDisplayConfig<DisplaySpectrumConfig>("SP-B").SelfAdaptionInitDark;
        Assert.Equal((100f, 100, 50, 1), (other.BeginIntegralTime, other.StepTime, other.StepCount, other.NumberOfAverage));

        var draft = new SpectrumConfigurationDraft(shared);
        draft.Config.AutoTestTime = 250;
        Assert.True(draft.TryApply(shared, out var error), error);
        var saved = JObject.FromObject(shared);
        Assert.Null(saved["SelfAdaptionInitDark"]);
        Assert.Equal(27f, (float)saved["BeginIntegralTime"]!);
        Assert.Equal(57d, (double)saved["SetEmissionSP100Config"]!["dMeanThreshold"]!);
        Assert.Equal("ND16", (string?)saved["ActiveCalibrationGroupName"]);
        Assert.Equal(3, (int)saved["CalibrationGroups"]![0]!["NDHoleIndex"]!);
        Assert.Equal("Wheel-A", (string?)saved["NDConfig"]!["NDBindDeviceCode"]);
        Assert.Equal(16, (int)saved["NDConfig"]!["LocalNDRates"]!["3"]!);
    }

    [Theory]
    [InlineData("0", false, "")]
    [InlineData("256", true, "COM256")]
    public void ExistingPortDeterminesInitialConnectionMode(string port, bool serial, string name)
    {
        var draft = new SpectrumConfigurationDraft(new ConfigSpectrum { ComPort = port });
        Assert.Equal(serial, draft.IsSerialConnection);
        Assert.Equal(name, draft.SerialPortName);
    }

    [Fact]
    public void DisabledSerialAlwaysSavesZeroAndKeepsSelectedPortInDraft()
    {
        var config = new ConfigSpectrum { ComPort = "7" };
        var draft = new SpectrumConfigurationDraft(config) { IsSerialConnection = false };
        Assert.True(draft.TryGetPort(out int port));
        Assert.Equal(0, port);
        Assert.True(draft.TryApply(config, out _));
        Assert.Equal("0", config.ComPort);
        Assert.Equal("COM7", draft.SerialPortName);
        draft.IsSerialConnection = true;
        Assert.True(draft.TryApply(config, out _));
        Assert.Equal("7", config.ComPort);
        Assert.Null(JObject.FromObject(config)["IsSerialConnection"]);
        Assert.Null(JObject.FromObject(config)["SerialPortName"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("COM0")]
    [InlineData("COM257")]
    [InlineData("COMabc")]
    public void EnabledSerialRequiresAnExplicitValidPort(string name)
    {
        var config = new ConfigSpectrum { Name = "before" };
        var draft = new SpectrumConfigurationDraft(config) { IsSerialConnection = true, SerialPortName = name };
        draft.Config.Name = "after";
        Assert.False(draft.TryApply(config, out string error));
        Assert.NotEmpty(error);
        Assert.Equal("before", config.Name);
        Assert.Equal("0", config.ComPort);
    }

    [Theory]
    [InlineData(" com12 ", "12")]
    [InlineData("256", "256")]
    public void EnabledSerialSavesLegacyNumericPort(string input, string expected)
    {
        var config = new ConfigSpectrum();
        var draft = new SpectrumConfigurationDraft(config) { IsSerialConnection = true, SerialPortName = input };
        draft.Config.BaudRate = 115200;
        Assert.True(draft.TryApply(config, out _));
        Assert.Equal(expected, config.ComPort);
        Assert.Equal(115200, config.BaudRate);
    }

    [Fact]
    public void InvalidBaudRateIsRejectedOnlyForSerialConnections()
    {
        var config = new ConfigSpectrum();
        var draft = new SpectrumConfigurationDraft(config) { IsSerialConnection = true, SerialPortName = "COM3" };
        draft.Config.BaudRate = 0;
        Assert.False(draft.TryApply(config, out _));
        Assert.Equal(9600, config.BaudRate);
        draft.IsSerialConnection = false;
        Assert.True(draft.TryApply(config, out _));
        Assert.Equal("0", config.ComPort);
    }

    [Fact]
    public void DraftEditsDoNotLeakThroughNestedObjectsOrCollections()
    {
        var config = new ConfigSpectrum { SN = "SN-1", WavelengthFile = "original.dat" };
        config.EnsureCalibrationGroups();
        config.NDConfig.LocalNDRates = new() { [0] = 2 };
        config.ActiveCalibrationGroup.NDHoleIndex = 0;
        var draft = new SpectrumConfigurationDraft(config);
        draft.Config.SN = "SN-2";
        draft.Config.WavelengthFile = "edited.dat";
        draft.Config.ShutterCfg.BaudRate = 115200;
        draft.Config.ShutterCfg.UseFilterWheel = true;
        draft.Config.ShutterCfg.FilterWheelDeviceCode = "ND-1";
        draft.Config.ShutterCfg.DarkPort = 2;
        draft.Config.NDConfig.LocalNDRates![0] = 9;
        draft.Config.ActiveCalibrationGroup.NDHoleIndex = 1;
        draft.Config.CalibrationGroups.Add(new SpectrumCalibrationGroup { GroupName = "Other" });
        Assert.Equal("SN-1", config.SN);
        Assert.Equal("original.dat", config.ActiveCalibrationGroup.WavelengthFile);
        Assert.Equal(9600, config.ShutterCfg.BaudRate);
        Assert.False(config.ShutterCfg.UseFilterWheel);
        Assert.Equal("a", config.ShutterCfg.OpenCmd);
        Assert.Equal("b", config.ShutterCfg.CloseCmd);
        Assert.Equal(string.Empty, config.ShutterCfg.FilterWheelDeviceCode);
        Assert.Equal(0, config.ShutterCfg.DarkPort);
        Assert.Equal(2, Assert.Single(config.NDConfig.LocalNDRates!).Value);
        Assert.Equal(0, Assert.Single(config.CalibrationGroups).NDHoleIndex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiredNdFieldsAreIgnoredWhenLoadingAndOmittedWhenSaving(bool enabled)
    {
        string json = $$"""
            {
              "SN": "SN-1",
              "WavelengthFile": "D:/calibration/wavelength.dat",
              "MaguideFile": "D:/calibration/magnitude.dat",
              "CalibrationGroups": [{ "GroupName": "ND64", "NDHoleIndex": 2 }],
              "ActiveCalibrationGroupName": "ND64",
              "NDConfig": {
                "IsNDPort": {{(enabled ? "true" : "false")}},
                "NDMaxExpTime": 0.0,
                "NDMinExpTime": 0.0,
                "NDRate": [0, 8],
                "NDCaliNameGroups": ["Default", "ND8"],
                "LocalNDRates": { "2": 64 },
                "LocalNDPortCount": 12
              }
            }
            """;
        var config = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigSpectrum>(json);
        var draft = new SpectrumConfigurationDraft(config);
        draft.Config.NDConfig.EnableResetND = true;

        Assert.True(draft.TryApply(config, out string error), error);
        Assert.Equal("SN-1", config.SN);
        Assert.Equal("D:/calibration/wavelength.dat", config.WavelengthFile);
        Assert.Equal("D:/calibration/magnitude.dat", config.MaguideFile);
        Assert.Equal("ND64", config.ActiveCalibrationGroupName);
        Assert.Equal(2, config.ActiveCalibrationGroup.NDHoleIndex);
        Assert.Equal(enabled, config.NDConfig.IsNDPort);
        Assert.True(config.NDConfig.EnableResetND);
        Assert.Equal(64, config.NDConfig.LocalNDRates![2]);
        Assert.Equal(12, config.NDConfig.LocalNDPortCount);
        var nd = Assert.IsType<JObject>(JObject.FromObject(config)[nameof(ConfigSpectrum.NDConfig)]);
        Assert.Null(nd["NDMinExpTime"]);
        Assert.Null(nd["NDMaxExpTime"]);
        Assert.Null(nd["NDRate"]);
        Assert.Null(nd["NDCaliNameGroups"]);
    }

    [Fact]
    public void ApplyPreservesLiveSubscribersAndDoesNotShareDraftCollections()
    {
        var config = new ConfigSpectrum { SN = "SN-1" };
        config.EnsureCalibrationGroups();
        var draft = new SpectrumConfigurationDraft(config);
        draft.Config.SN = " SN-2 ";
        draft.Config.CalibrationGroups.Add(new SpectrumCalibrationGroup { GroupName = "Other" });
        int notifications = 0;
        config.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(config.SN)) notifications++; };
        Assert.True(draft.TryApply(config, out _));
        Assert.Equal("SN-2", config.SN);
        Assert.True(notifications > 0);
        Assert.Equal(2, config.CalibrationGroups.Count);
        draft.Config.CalibrationGroups.Clear();
        Assert.Equal(2, config.CalibrationGroups.Count);
    }

    [Theory]
    [InlineData(" 0 ", null)]
    [InlineData(" 0 ", " LEGACY ")]
    [InlineData("999", " LEGACY ")]
    public void DisplayOnlyChangesStayLocalAndNotifyTheLiveSpectrum(string savedPort, string? savedSerial)
    {
        var config = new ConfigSpectrum { ComPort = savedPort, SN = savedSerial! };
        var display = new DisplaySpectrumConfig { UseLocalSpectrum = false, Divisor = 3 };
        var draft = new SpectrumConfigurationDraft(config, display);
        bool? notifiedFluxMode = null;
        display.IsIsLuminousFluxModeChanged += (_, value) => notifiedFluxMode = value;
        var originalConfig = JObject.FromObject(config);
        Assert.False(draft.DisplayConfig.UseLocalSpectrum);
        Assert.False(draft.DisplayConfig.IsLuminousFluxMode);
        Assert.Equal(3, draft.DisplayConfig.Divisor);

        draft.DisplayConfig.UseLocalSpectrum = true;
        draft.DisplayConfig.IsLuminousFluxMode = true;
        draft.DisplayConfig.Divisor = 2.5;
        draft.Config.SN = savedSerial?.Trim() ?? string.Empty;
        Assert.False(display.UseLocalSpectrum);
        Assert.False(display.IsLuminousFluxMode);
        Assert.Equal(3, display.Divisor);
        Assert.Null(notifiedFluxMode);

        Assert.True(draft.TryApply(config, out _, display));
        Assert.True(draft.DisplaySettingsChanged);
        Assert.False(draft.ServiceSettingsChanged);
        Assert.True(JToken.DeepEquals(originalConfig, JObject.FromObject(config)));
        Assert.True(display.UseLocalSpectrum);
        Assert.True(display.IsLuminousFluxMode);
        Assert.True(notifiedFluxMode);
        Assert.Equal(2.5, display.Divisor);
        var restored = JObject.FromObject(display).ToObject<DisplaySpectrumConfig>()!;
        Assert.True(restored.UseLocalSpectrum);
        Assert.True(restored.IsLuminousFluxMode);
        Assert.Equal(2.5, restored.Divisor);
    }

    [Fact]
    public void ExistingDisplayConfigWithoutFluxFactorUsesOne()
    {
        var display = JObject.Parse("{\"IsLuminousFluxMode\":true}").ToObject<DisplaySpectrumConfig>()!;
        var draft = new SpectrumConfigurationDraft(new ConfigSpectrum(), display);

        Assert.Equal(1, draft.DisplayConfig.Divisor);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(double.NaN)]
    public void InvalidFluxFactorPreventsApplyingDisplayAndServiceEdits(double divisor)
    {
        var config = new ConfigSpectrum { SN = "SN-1" };
        var display = new DisplaySpectrumConfig();
        var draft = new SpectrumConfigurationDraft(config, display);
        draft.DisplayConfig.IsLuminousFluxMode = true;
        draft.DisplayConfig.Divisor = divisor;
        draft.Config.SN = "SN-2";

        Assert.False(draft.TryApply(config, out string error, display));
        Assert.NotEmpty(error);
        Assert.False(draft.DisplaySettingsChanged);
        Assert.False(draft.ServiceSettingsChanged);
        Assert.False(display.IsLuminousFluxMode);
        Assert.Equal(1, display.Divisor);
        Assert.Equal("SN-1", config.SN);
    }

    [Fact]
    public void LegacyInvalidFluxFactorCanBeKeptUntilFluxModeIsEnabled()
    {
        var config = new ConfigSpectrum();
        var display = new DisplaySpectrumConfig { Divisor = 0 };
        var draft = new SpectrumConfigurationDraft(config, display);
        draft.DisplayConfig.UseLocalSpectrum = false;

        Assert.True(draft.TryApply(config, out string error, display), error);
        Assert.False(display.UseLocalSpectrum);
        Assert.Equal(0, display.Divisor);

        draft.DisplayConfig.IsLuminousFluxMode = true;

        Assert.False(draft.TryApply(config, out error, display));
        Assert.NotEmpty(error);
        Assert.False(display.IsLuminousFluxMode);
    }

    [Fact]
    public void InvalidServiceEditDoesNotApplyLocalDisplaySettings()
    {
        var config = new ConfigSpectrum();
        var display = new DisplaySpectrumConfig();
        var draft = new SpectrumConfigurationDraft(config, display) { IsSerialConnection = true };
        draft.DisplayConfig.UseLocalSpectrum = false;
        draft.DisplayConfig.IsLuminousFluxMode = true;

        Assert.False(draft.TryApply(config, out _, display));
        Assert.False(draft.DisplaySettingsChanged);
        Assert.False(draft.ServiceSettingsChanged);
        Assert.True(display.UseLocalSpectrum);
        Assert.False(display.IsLuminousFluxMode);
    }

    [Fact]
    public void SpectrumDeviceEditsKeepTheLatestSharedDataPath()
    {
        var config = new ConfigSpectrum { FileServerCfg = { DataBasePath = @"D:\Original" } };
        var draft = new SpectrumConfigurationDraft(config);
        config.FileServerCfg.DataBasePath = @"D:\Unified";
        draft.Config.Name = "Renamed";

        Assert.True(draft.TryApply(config, out string error), error);
        Assert.Equal("Renamed", config.Name);
        Assert.Equal(@"D:\Unified", config.FileServerCfg.DataBasePath);
    }

    [Fact]
    public void ApplyKeepsLiveChangesToUntouchedDisplaySettings()
    {
        var config = new ConfigSpectrum();
        var display = new DisplaySpectrumConfig();
        var draft = new SpectrumConfigurationDraft(config, display);
        draft.DisplayConfig.IsLuminousFluxMode = true;
        display.UseLocalSpectrum = false;
        display.Divisor = 3.5;

        Assert.True(draft.TryApply(config, out _, display));
        Assert.True(draft.DisplaySettingsChanged);
        Assert.False(display.UseLocalSpectrum);
        Assert.True(display.IsLuminousFluxMode);
        Assert.Equal(3.5, display.Divisor);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApplyKeepsOnlyTheSelectedNdConnection(bool bound)
    {
        var config = new ConfigSpectrum();
        var draft = new SpectrumConfigurationDraft(config);
        draft.Config.NDConfig.IsBingNDDevice = bound;
        draft.Config.NDConfig.NDBindDeviceCode = "ND-1";
        draft.Config.NDConfig.SzComName = "COM5";
        Assert.True(draft.TryApply(config, out _));
        Assert.Equal(bound ? "ND-1" : "", config.NDConfig.NDBindDeviceCode);
        Assert.Equal(bound ? "" : "COM5", config.NDConfig.SzComName);
    }

    [Theory]
    [InlineData("", 5, 0)]
    [InlineData("ND-1", 5, 5)]
    [InlineData("ND-1", -1, 0)]
    [InlineData("ND-1", 5, -1)]
    public void EnabledFilterWheelRequiresBindingAndDistinctNonNegativePositions(string code, int measurementPort, int darkPort)
    {
        var config = new ConfigSpectrum();
        var draft = new SpectrumConfigurationDraft(config);
        draft.Config.IsShutterEnable = true;
        draft.Config.ShutterCfg.UseFilterWheel = true;
        draft.Config.ShutterCfg.FilterWheelDeviceCode = code;
        draft.Config.ShutterCfg.MeasurementPort = measurementPort;
        draft.Config.ShutterCfg.DarkPort = darkPort;
        Assert.False(draft.TryApply(config, out string error));
        Assert.NotEmpty(error);
        Assert.False(config.IsShutterEnable);
        // Disabled configurations can retain incomplete settings without affecting shutter behavior.
        draft.Config.IsShutterEnable = false;
        Assert.True(draft.TryApply(config, out _));
    }

    [Fact]
    public void NewSpectrumServiceUsesBForLightAndAForDarkInWizardAndSavedConfig()
    {
        Assert.True(DeviceServiceFactoryRegistry.TryGetFactory(ServiceTypes.Spectrum, out var factory));
        var draft = new DeviceCreationDraft(factory!);
        var preview = Assert.IsType<ConfigSpectrum>(draft.Config);
        Assert.Equal("b", preview.ShutterCfg.OpenCmd);
        Assert.Equal("a", preview.ShutterCfg.CloseCmd);
        preview.ComPort = "7";

        var config = factory!.CreateConfig(new DeviceServiceCreateContext("DEV.Spectrum.1", "Spectrum"));
        DeviceCreationDraft.Apply(config, draft.CaptureChanges());
        var saved = JObject.FromObject(config);
        Assert.Equal("7", (string?)saved["ComPort"]);
        Assert.Equal("b", (string?)saved["ShutterCfg"]!["OpenCmd"]);
        Assert.Equal("a", (string?)saved["ShutterCfg"]!["CloseCmd"]);
    }

    [Theory]
    [InlineData("{}", "a", "b")]
    [InlineData("""{"ShutterCfg":null}""", "a", "b")]
    [InlineData("""{"ShutterCfg":{"OpenCmd":"b","CloseCmd":"a"}}""", "b", "a")]
    [InlineData("""{"ShutterCfg":{"OpenCmd":"OPEN","CloseCmd":"CLOSE"}}""", "OPEN", "CLOSE")]
    [InlineData("""{"ShutterCfg":{"OpenCmd":"OPEN"}}""", "OPEN", "b")]
    [InlineData("""{"ShutterCfg":{"CloseCmd":"CLOSE"}}""", "a", "CLOSE")]
    public void ExistingServiceKeepsExplicitCommandsAndLegacyFallbacksAfterEditing(string json, string open, string close)
    {
        var config = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigSpectrum>(json);
        Assert.Equal(open, config.ShutterCfg.OpenCmd);
        Assert.Equal(close, config.ShutterCfg.CloseCmd);

        var draft = new SpectrumConfigurationDraft(config);
        draft.Config.ShutterCfg.BaudRate = 115200;
        Assert.True(draft.TryApply(config, out string error), error);
        Assert.Equal(115200, config.ShutterCfg.BaudRate);
        Assert.Equal(open, config.ShutterCfg.OpenCmd);
        Assert.Equal(close, config.ShutterCfg.CloseCmd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FilterWheelSettingsRoundTripWithServiceCommandsAndIgnoreLegacyShutterDirection(bool legacyDirection)
    {
        var legacy = JObject.FromObject(new { ShutterCfg = new { Addr = "COM7", OpenCmd = "OPEN", CloseCmd = "CLOSE", OpenForDark = legacyDirection } });
        var config = legacy.ToObject<ConfigSpectrum>()!;
        Assert.False(config.ShutterCfg.ReverseLocalShutter);
        Assert.False(config.ShutterCfg.UseFilterWheel);
        Assert.Equal(5, config.ShutterCfg.MeasurementPort);
        Assert.Equal(0, config.ShutterCfg.DarkPort);
        var draft = new SpectrumConfigurationDraft(config);
        draft.Config.IsShutterEnable = true;
        draft.Config.ShutterCfg.UseFilterWheel = true;
        draft.Config.ShutterCfg.FilterWheelDeviceCode = "ND-1";
        draft.Config.ShutterCfg.MeasurementPort = 3;
        draft.Config.ShutterCfg.DarkPort = 2;
        Assert.True(draft.TryApply(config, out _));
        var payload = JObject.FromObject(config);
        Assert.Null(payload["UseFilterWheel"]);
        Assert.Null(payload["ShutterCfg"]!["OpenForDark"]);
        Assert.Null(payload["ShutterCfg"]!["ReverseLocalShutter"]);
        var restored = payload.ToObject<ConfigSpectrum>()!;
        Assert.True(restored.ShutterCfg.UseFilterWheel);
        Assert.Equal("ND-1", restored.ShutterCfg.FilterWheelDeviceCode);
        Assert.Equal(3, restored.ShutterCfg.MeasurementPort);
        Assert.Equal(2, restored.ShutterCfg.DarkPort);
        Assert.Equal("COM7", restored.ShutterCfg.Addr);
        Assert.Equal("OPEN", restored.ShutterCfg.OpenCmd);
        Assert.Equal("CLOSE", restored.ShutterCfg.CloseCmd);
    }

    [Fact]
    public void SwitchingBackendsPreservesTheExistingLocalShutterDirectionAndServiceCommands()
    {
        var config = new ConfigSpectrum { IsShutterEnable = true };
        config.ShutterCfg.OpenCmd = "b";
        config.ShutterCfg.CloseCmd = "a";
        var originalConfig = JObject.FromObject(config);
        var display = JObject.Parse("""{"UseLocalSpectrum":true,"ReverseLocalShutter":true}""").ToObject<DisplaySpectrumConfig>()!;
        var draft = new SpectrumConfigurationDraft(config, display);
        draft.DisplayConfig.UseLocalSpectrum = false;
        Assert.True(draft.TryApply(config, out _, display));
        Assert.True(draft.DisplaySettingsChanged);
        Assert.False(draft.ServiceSettingsChanged);
        var servicePayload = JObject.FromObject(config);
        Assert.True(JToken.DeepEquals(originalConfig, servicePayload));
        Assert.Null(servicePayload["ShutterCfg"]!["ReverseLocalShutter"]);

        var restored = JObject.FromObject(display).ToObject<DisplaySpectrumConfig>()!;
        Assert.True(restored.ReverseLocalShutter);
        var reopened = new SpectrumConfigurationDraft(config, restored);
        reopened.DisplayConfig.UseLocalSpectrum = true;
        Assert.True(reopened.TryApply(config, out _, restored));
        Assert.True(restored.ReverseLocalShutter);
        Assert.False(reopened.ServiceSettingsChanged);
        Assert.True(JToken.DeepEquals(originalConfig, JObject.FromObject(config)));
    }

}
