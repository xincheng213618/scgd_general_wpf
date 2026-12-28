using ColorVision.Engine.Backup;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.PG;
using ColorVision.Engine.Services.Devices.Sensor;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Settings.Maintenance;
using ColorVision.UI;
using ColorVision.UI.Search;
using Newtonsoft.Json.Linq;
using System.IO;
using System.IO.Compression;

namespace ColorVision.UI.Tests;

public sealed partial class WorkstationBackupTests
{
    [Fact]
    public Task DeviceSnapshotReplacesAllSavedAndLiveDevicesInOneSettingsCommit() =>
        WpfTestHost.Invoke(async () =>
        {
            var source = Settings("A.json", """{"SearchConfig":{"EnableMenuIndex":false}}""");
            var devices = new DisplayConfigManager();
            source.Configs[typeof(DisplayConfigManager)] = devices;
            var camera = devices.GetDisplayConfig<DisplayCameraConfig>("Camera-A");
            camera.UseLocalCamera = false;
            camera.LocalAutoConnect = true;
            camera.ExpTime = 88;
            camera.ExpTimeR = 42;
            camera.CalibrationTemplateIndex = 90;
            camera.LocalAutoFocusChartDirectory = "source-only";
            camera.SavedMotorPositions.Add(555);
            camera.LocalAutoExposureConfig.MaxExpTime = 15600;
            camera.LocalAutoExposureJson = new JObject { ["expTimeCfg"] = JObject.FromObject(camera.LocalAutoExposureConfig) }.ToString();
            var focus = new LocalAutoFocusParameters(default, 800, 1600, 200, 50, 0.5, 10, 1, 10000);
            camera.LocalAutoFocusJson = (focus with { Maximum = 1800 }).ToJson();
            camera.LocalAutoFocusCopies.Add("OldFocus", focus.ToJson());
            camera.LocalAutoFocusOriginalName = "OldFocus";
            devices.GetDisplayConfig<DisplayCalibrationConfig>("Cal").UseLocalCalibration = false;
            var smu = devices.GetDisplayConfig<DisplaySMUConfig>("Smu");
            smu.IsUseLimitSigned = false;
            smu.ChannelA.VoltageSource.MeasureVal = 2.5;
            smu.ChannelB.CurrentSource.LmtVal = 4.2;
            smu.ChannelA.V = 111.5;
            smu.ChannelB.I = 212.5;
            devices.GetDisplayConfig<DisplayPGConfig>("Pg").CommandTimeout = 3456;
            var sensor = devices.GetDisplayConfig<DisplaySensorConfig>("Sensor");
            sensor.ConnectTimeout = 7500;
            sensor.DataBits = 5;
            var wheel = devices.GetDisplayConfig<DisplayCfwPortConfig>("Wheel");
            wheel.UseLocalCfwPort = true;
            wheel.TargetPortNum = 12;
            var spectrum = devices.GetDisplayConfig<DisplaySpectrumConfig>("Spectrum");
            spectrum.AveNum = 7;
            spectrum.ManualVoltage = 3.5;
            spectrum.ManualCurrent = 32;
            spectrum.ApplySmuReadings(55, 66, () => true);
            var provider = new DeviceRuntimeBackupProvider();
            var app = new ApplicationSettingsBackupProvider();
            Assert.True(BackupItem.ForExport(provider, new ConfigHandler.SectionTransfer(source)).Available);
            string path = FileInTest("devices.xbak");
            await WorkstationBackup.CreateAsync(path, [app, provider], source, _ => { });
            var expected = new JObject();
            using (var file = ZipFile.OpenRead(path))
            using (var reader = new StreamReader(file.GetEntry("settings/device-runtime.json")!.Open()))
            {
                var payload = reader.ReadToEnd();
                var captured = JObject.Parse(payload);
                Assert.Equal(7, captured.Count);
                foreach (var device in captured.Properties())
                    expected.Add(device.Name, device.Value["settings"]!);
                Assert.Null(captured["Smu"]!["settings"]!["ChannelA"]!["V"]);
                Assert.Null(captured["Smu"]!["settings"]!["ChannelB"]!["I"]);
                foreach (string excluded in new[] { "source-only", "CalibrationTemplateIndex", "SavedMotorPositions", "TargetPortNum", "DataBits" })
                    Assert.DoesNotContain(excluded, payload);
            }
            var target = Settings("B.json", """
                {"ColorVision.Engine.Services.DisplayConfigManager":{"Object":{
                    "Camera-A":{"UseLocalCamera":true,"ExpTime":5,"ExpTimeLog":1.6094379,"ExpTimeRLog":1.2,"CalibrationTemplateIndex":2,"LocalAutoFocusChartDirectory":"B","CustomValue":"old","SavedMotorPositions":[111]},
                    "Wheel":{"UseLocalCfwPort":false,"TargetPortNum":1},
                    "Smu":{"UseLocalSmu":true,"ChannelA":{"V":3.75},"ChannelB":{"I":4.25}},
                    "Other":{"UseLocalCamera":true,"Gain":17},
                    "Sensor":{"UseLocalSensor":true,"DataBits":7}}},
                 "OtherProject":{"Hidden":true}}
                """);
            target.LoadConfigs();
            var existing = target.GetRequiredService<DisplayConfigManager>().GetDisplayConfig<DisplayCameraConfig>("Camera-A");
            existing.LocalAutoFocusChartDirectory = "live B";
            target.GetRequiredService<DisplayConfigManager>().GetDisplayConfig<DisplayPGConfig>("OnlyInMemory").CommandTimeout = 9999;
            string prior = File.ReadAllText(target.ConfigFilePath);
            using var package = new WorkstationArchive(path);
            var review = new List<string>();
            await WorkstationBackup.RestoreAsync(package, [provider, app], target, review.Add, previewOnly: true);
            Assert.Equal(prior, File.ReadAllText(target.ConfigFilePath));
            Assert.False(Directory.Exists(target.BackupFolderPath));
            Assert.Same(existing, target.GetRequiredService<DisplayConfigManager>().GetDisplayConfig<DisplayCameraConfig>("Camera-A"));
            Assert.Contains(review, line => line.Contains("Camera-A") && line.Contains(Engine.EngineLocalization.Get("服务模式"))
                && line.Contains(Engine.EngineLocalization.Get("本地自动连接已开启")));
            await WorkstationBackup.RestoreAsync(package, [provider, app], target, _ => { });
            string recovery = Assert.Single(Directory.GetFiles(target.BackupFolderPath, "*.json", SearchOption.AllDirectories));
            Assert.Equal(prior, File.ReadAllText(recovery));
            Assert.False(target.GetRequiredService<SearchConfig>().EnableMenuIndex);
            var restored = target.GetRequiredService<DisplayConfigManager>();
            Assert.True(JToken.DeepEquals(expected, restored.Object));
            var actual = restored.GetDisplayConfig<DisplayCameraConfig>("Camera-A");
            Assert.False(actual.UseLocalCamera);
            Assert.True(actual.LocalAutoConnect);
            Assert.Equal(88, actual.ExpTime);
            Assert.Equal(42, actual.ExpTimeR);
            Assert.Equal(0, actual.CalibrationTemplateIndex);
            Assert.Empty(actual.LocalAutoFocusChartDirectory);
            Assert.Empty(actual.SavedMotorPositions);
            Assert.Equal(15600, actual.LocalAutoExposureConfig.MaxExpTime);
            Assert.Equal(camera.LocalAutoExposureJson, actual.LocalAutoExposureJson);
            Assert.Equal(1800, LocalAutoFocusParameters.ReadDevice(actual)!.Maximum);
            Assert.Equal(focus, LocalAutoFocusParameters.ReadLegacy(actual, null, out var key));
            Assert.Equal("OldFocus", key);
            Assert.False(restored.GetDisplayConfig<DisplayCalibrationConfig>("Cal").UseLocalCalibration);
            var actualSmu = restored.GetDisplayConfig<DisplaySMUConfig>("Smu");
            Assert.False(actualSmu.IsUseLimitSigned);
            Assert.Equal(2.5, actualSmu.ChannelA.VoltageSource.MeasureVal);
            Assert.Equal(4.2, actualSmu.ChannelB.CurrentSource.LmtVal);
            Assert.Null(actualSmu.ChannelA.V);
            Assert.Null(actualSmu.ChannelB.I);
            Assert.Equal(3456, restored.GetDisplayConfig<DisplayPGConfig>("Pg").CommandTimeout);
            Assert.Equal(7500, restored.GetDisplayConfig<DisplaySensorConfig>("Sensor").ConnectTimeout);
            Assert.Equal(8, restored.GetDisplayConfig<DisplaySensorConfig>("Sensor").DataBits);
            Assert.True(restored.GetDisplayConfig<DisplayCfwPortConfig>("Wheel").UseLocalCfwPort);
            Assert.Null(restored.GetDisplayConfig<DisplayCfwPortConfig>("Wheel").TargetPortNum);
            var actualSpectrum = restored.GetDisplayConfig<DisplaySpectrumConfig>("Spectrum");
            Assert.Equal(7, actualSpectrum.AveNum);
            Assert.Equal((3.5, 32d), actualSpectrum.ReadElectricalInputs());
            target.SaveConfigs();
            var saved = JObject.Parse(File.ReadAllText(target.ConfigFilePath));
            Assert.True(saved["OtherProject"]!["Hidden"]!.Value<bool>());
            var map = saved[ConfigSectionNames.GetSectionName(typeof(DisplayConfigManager))]!["Object"]!;
            Assert.Null(map["Other"]);
            Assert.Null(map["OnlyInMemory"]);
            Assert.Null(map["Camera-A"]!["CustomValue"]);
            Assert.NotEqual("live B", (string?)map["Camera-A"]!["LocalAutoFocusChartDirectory"]);
        });

    [Fact]
    public async Task SavedLegacyDeviceFieldsIdentifyOneBackendWithoutTransferringPhysicalSettings()
    {
        var source = Settings("old-A.json", """
            {"DisplayConfigManager":{"Object":{
              "Cam":{"ExpTimeR":12,"Gain":4.5,"LocalAutoConnect":true},
              "Reader":{"ConnectTimeout":8200,"DataBits":5},
              "Unknown":{"LocalAutoConnect":true},
              "Algorithm":{"LastSelectGroup":"All"}}}}
            """);
        var provider = new DeviceRuntimeBackupProvider();
        string path = FileInTest("legacy-devices.xbak");
        await WorkstationBackup.CreateAsync(path, [provider], source, _ => { });
        using var package = new WorkstationArchive(path);
        var target = Settings("old-B.json", """
            {"DisplayConfigManager":{"Object":{
              "Cam":{"CalibrationTemplateIndex":7,"OldCustom":101},
              "Reader":{"DataBits":8},
              "Other":{"UseLocalCamera":true}}}}
            """);
        await WorkstationBackup.RestoreAsync(package, [provider], target, _ => { });
        target.SaveConfigs();
        var map = target.GetRequiredService<DisplayConfigManager>().Object;
        Assert.Equal(2, map.Count);
        Assert.Equal(4.5, map["Cam"]!["Gain"]!.Value<double>());
        Assert.Equal(12, map["Cam"]!["ExpTimeR"]!.Value<int>());
        Assert.Null(map["Cam"]!["CalibrationTemplateIndex"]);
        Assert.Null(map["Cam"]!["OldCustom"]);
        Assert.Null(map["Other"]);
        Assert.Equal(8200, map["Reader"]!["ConnectTimeout"]!.Value<int>());
        Assert.Null(map["Reader"]!["DataBits"]);
        Assert.Null(JObject.Parse(File.ReadAllText(target.ConfigFilePath))["DisplayConfigManager"]);
    }

    [Fact]
    public async Task LegacySpectrumAndFilterWheelCanBothHavePortNumWithoutTransferringPositions()
    {
        var source = Settings("source.json", """
            {"ColorVision.Engine.Services.DisplayConfigManager":{"Object":{
                "A":{"UseLocalSpectrum":false,"PortNum":1,"AveNum":7},
                "B":{"UseLocalCfwPort":true,"PortNum":2,"TargetPortNum":4},
                "C":{"IsAutoIntTime":true,"PortNum":3}}}}
            """);
        var provider = new DeviceRuntimeBackupProvider();
        string path = FileInTest("legacy-positions.xbak");
        Assert.Null(provider.GetExportIssue(new ConfigHandler.SectionTransfer(source)));
        await WorkstationBackup.CreateAsync(path, [provider], source, _ => { });
        using var backup = new WorkstationArchive(path);
        var target = Settings("target.json", "{}");
        await WorkstationBackup.RestoreAsync(backup, [provider], target, _ => { });
        var map = target.GetRequiredService<DisplayConfigManager>().Object;
        Assert.Equal(3, map.Count);
        Assert.False(map["A"]!["UseLocalSpectrum"]!.Value<bool>());
        Assert.Equal(7, map["A"]!["AveNum"]!.Value<int>());
        Assert.True(map["B"]!["UseLocalCfwPort"]!.Value<bool>());
        Assert.True(map["C"]!["IsAutoIntTime"]!.Value<bool>());
        Assert.DoesNotContain("PortNum", map.ToString());
    }

    [Fact]
    public async Task ConflictingSpectrumAndWheelModesStillBlockBackupAndIdentifyTheDevice()
    {
        var source = Settings("conflict.json", """
            {"DisplayConfigManager":{"Object":{
                "mixed-device":{"UseLocalSpectrum":false,"UseLocalCfwPort":true,"PortNum":1}}}}
            """);
        string path = FileInTest("conflict.xbak");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            WorkstationBackup.CreateAsync(path, [new DeviceRuntimeBackupProvider()], source, _ => { }));
        Assert.Contains("mixed-device", error.Message);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeviceSectionIsReplacedOnlyWhenPresentInThePackage(bool containsDevices)
    {
        var source = Settings("A.json", """
            {"DisplayConfigManager":{"Object":{
                "D":{"UseLocalCamera":true,"Gain":3},"PG":{"UseLocalPG":true},"Reader":{"UseLocalSensor":false}}}}
            """);
        var target = Settings("B.json", """
            {"DisplayConfigManager":{"Object":{"StaleAlias":{"UseLocalCamera":true}}},
             "ColorVision.Engine.Services.DisplayConfigManager":{"UnrelatedOldField":1,"Object":{
                "D":{"UseLocalPG":true},"pg":{"UseLocalPG":false},"Reader":{"LocalAutoConnect":true},
                "B-only":{"UseLocalCamera":true}}},
             "OtherProject":{"Value":123}}
            """);
        string original = File.ReadAllText(target.ConfigFilePath);
        var provider = new DeviceRuntimeBackupProvider();
        var sql = new FixtureProvider("mysql", "SELECT 1;");
        string path = FileInTest("package.xbak");
        await WorkstationBackup.CreateAsync(path, containsDevices ? [sql, provider] : [sql], source, _ => { });
        using var backup = new WorkstationArchive(path);
        await WorkstationBackup.RestoreAsync(backup, [sql, provider], target, _ => { });
        Assert.True(sql.Applied);
        if (!containsDevices)
        {
            Assert.Equal(original, File.ReadAllText(target.ConfigFilePath));
            Assert.False(Directory.Exists(target.BackupFolderPath));
            return;
        }

        var file = JObject.Parse(File.ReadAllText(target.ConfigFilePath));
        Assert.Null(file["DisplayConfigManager"]);
        Assert.Equal(123, file["OtherProject"]!["Value"]!.Value<int>());
        var expected = JObject.Parse(File.ReadAllText(source.ConfigFilePath))["DisplayConfigManager"];
        Assert.True(JToken.DeepEquals(expected, file[ConfigSectionNames.GetSectionName(typeof(DisplayConfigManager))]));
        Assert.Equal(original, File.ReadAllText(Assert.Single(Directory.GetFiles(target.BackupFolderPath, "*.json", SearchOption.AllDirectories))));
    }

    [Theory]
    [InlineData("""{"D":{"kind":"camera","settings":{"UseLocalCamera":true,"Port":42}}}""")]
    [InlineData("""{"D":{"kind":"camera","settings":{"UseLocalCamera":true,"LocalAutoExposureJson":"{}"}}}""")]
    [InlineData("""{"D":{"kind":"camera","settings":{"UseLocalCamera":true,"LocalAutoFocusChartDirectory":"overwrite"}}}""")]
    [InlineData("""{"D":{"kind":"camera","settings":{"UseLocalCamera":true,"UseLocalPG":true}}}""")]
    [InlineData("""{"D":{"kind":"camera","settings":{"UseLocalCamera":true,"FlipMode":9999}}}""")]
    [InlineData("""{"D":{"kind":"camera","settings":{"UseLocalPG":false}}}""")]
    [InlineData("""{"D":{"kind":"missing","settings":{"UseLocalPG":false}}}""")]
    [InlineData("""{"D":{"kind":"pg","settings":{"CommandTimeout":1.8}}}""")]
    [InlineData("""{"D":{"kind":"smu","settings":{"ChannelA":{"VoltageSource":{"MeasureVal":1},"I":23}}}}""")]
    [InlineData("""{"D":{"kind":"camera","settings":{"LocalAutoFocusOriginalName":"Broken link","LocalAutoFocusCopies":{}}}}""")]
    public async Task InvalidDevicePayloadFailsBeforeTheDatabaseOrSharedSettingsAreWritten(string payload)
    {
        var target = Settings("target.json", """{"DisplayConfigManager":{"Object":{"D":{"UseLocalPG":false}}}}""");
        var original = File.ReadAllText(target.ConfigFilePath);
        var sql = new FixtureProvider("mysql", "SELECT 1;");
        string path = FileInTest("tampered.xbak");
        var provider = new DeviceRuntimeBackupProvider();
        await WorkstationBackup.CreateAsync(path, [sql, new FixtureProvider(provider.Id, payload)], target, _ => { });
        using var package = new WorkstationArchive(path);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WorkstationBackup.RestoreAsync(package, [sql, provider], target, _ => { }));
        Assert.False(sql.Applied);
        Assert.False(Directory.Exists(target.BackupFolderPath));
        Assert.Equal(original, File.ReadAllText(target.ConfigFilePath));
    }
}
