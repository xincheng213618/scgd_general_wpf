using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.Types;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

[Collection(AuthorizationStateTestGroup.CollectionName)]
public sealed class VidMotorSpeedPersistenceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SaveTouchesOnlySixAuthoritativeSettingsAndRejectsChangedPort(bool bound) => WithMotor(bound, (device, dao, persisted, expected) =>
    {
        var requested = new VidMotorSpeedParameters(101, 202, 303, 404, 505, 606);
        var target = Assert.IsType<DeviceCamera.MotorSettingsTarget>(device.CaptureMotorSettingsTarget());

        device.SaveVidMotorSpeedParameters(target, requested);

        expected["MotorConfig"]!["Run_nSpeed"] = 101;
        expected["MotorConfig"]!["Run_nAcc"] = 202;
        expected["MotorConfig"]!["Run_ndec"] = 303;
        expected["MotorConfig"]!["Home_nAcc"] = 404;
        expected["MotorConfig"]!["Home_nHighSpeed"] = 505;
        expected["MotorConfig"]!["Home_nLowSpeed"] = 606;
        JObject? stored = JsonConvert.DeserializeObject<JObject>(dao.GetById(persisted.Id)!.Value!,
            new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
        Assert.True(JToken.DeepEquals(expected, stored));
        Assert.Equal(requested, LocalMotorSettings.FromConfig(device.Config.MotorConfig).SpeedParameters);
        if (bound)
        {
            Assert.Equal(requested, LocalMotorSettings.FromConfig(device.PhyCamera!.Config.MotorConfig).SpeedParameters);
        }

        SysResourceModel changed = dao.GetById(persisted.Id)!;
        expected["MotorConfig"]!["SzComName"] = "COM43";
        changed.Value = expected.ToString(Formatting.None);
        dao.Save(changed);
        Assert.Throws<InvalidOperationException>(() => device.SaveVidMotorSpeedParameters(target, requested with { RunSpeed = 999 }));
        Assert.Equal(changed.Value, dao.GetById(persisted.Id)!.Value);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TravelEditorOnlySavesTheAuthoritativeLimitsAndRequiresReconnect(bool bound) => WithMotor(bound, (device, dao, persisted, expected) =>
    {
        var display = device.DisplayConfig;
        display.ExpTime = display.ExpTimeR = 350;
        display.Gain = 10;
        display.LocalAutoFocusJson = new LocalAutoFocusParameters(cvColorVision.EvaFunc.Variance,
            500, 7000, 500, 50, 0.3, 200, 0, 300000).ToJson();
        string? focus = display.LocalAutoFocusJson;
        var window = new FocusAnalysisWindow(device);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            Assert.Contains(EngineLocalization.Get(bound ? "FocusAnalysis_Physical" : "FocusAnalysis_Logical"), window.RangeText.Text);
            Assert.True(window.TravelButton.IsEnabled);
            Click(window.TravelButton);
            Assert.False(window.RunButton.IsEnabled);
            Assert.True(window.SaveTravelButton.IsEnabled);
            Assert.Equal("0", window.MotorMinBox.Text);
            Assert.Equal("7800", window.MotorMaxBox.Text);
            window.MotorMinBox.Text = "100";
            window.MotorMaxBox.Text = "100";
            Click(window.SaveTravelButton);
            Assert.Equal(Visibility.Visible, window.TravelEditor.Visibility);
            Assert.Equal(persisted.Value, dao.GetById(persisted.Id)!.Value);
            window.MotorMinBox.Text = "-10";
            window.MotorMaxBox.Text = "780000";
            Click(window.SaveTravelButton);
            Assert.Equal(Visibility.Collapsed, window.TravelEditor.Visibility);
            Assert.False(window.RunButton.IsEnabled);
            Assert.False(window.TravelButton.IsEnabled);
            Assert.Equal(EngineLocalization.Get("FocusAnalysis_Reconnect"), window.PlanText.Text);
            Assert.True(device.CameraBackend.LocalOwned);
            Assert.False(device.CameraBackend.IsCommandRunning);
            Assert.Equal(350, display.ExpTime);
            Assert.Equal(350, display.ExpTimeR);
            Assert.Equal(10, display.Gain);
            Assert.Equal(focus, display.LocalAutoFocusJson);
            expected["MotorConfig"]!["MinPosition"] = -10;
            expected["MotorConfig"]!["MaxPosition"] = 780000;
            JObject? stored = JsonConvert.DeserializeObject<JObject>(dao.GetById(persisted.Id)!.Value!,
                new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
            Assert.True(JToken.DeepEquals(expected, stored));
            Assert.Equal((-10, 780000), (device.Config.MotorConfig.MinPosition, device.Config.MotorConfig.MaxPosition));
            if (bound)
            {
                var physical = device.PhyCamera!.Config.MotorConfig;
                Assert.Equal((-10, 780000), (physical.MinPosition, physical.MaxPosition));
            }
        }
        finally { window.Close(); }
        var reopened = new FocusAnalysisWindow(device);
        try
        {
            Assert.False(reopened.RunButton.IsEnabled);
            Assert.Equal(EngineLocalization.Get("FocusAnalysis_Reconnect"), reopened.PlanText.Text);
        }
        finally { reopened.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SignedVidLimitsSurviveSavingAndReconnecting(bool bound) => WithMotor(bound, (device, dao, persisted, _) =>
    {
        var target = Assert.IsType<DeviceCamera.MotorSettingsTarget>(device.CaptureMotorSettingsTarget());
        device.SaveMotorTravel(target, -10, 780000);
        var stored = JObject.Parse(dao.GetById(persisted.Id)!.Value!)["MotorConfig"]!;
        Assert.Equal(-10, stored.Value<int>("MinPosition"));
        Assert.Equal(780000, stored.Value<int>("MaxPosition"));
        device.LocalCameraSession.Close(true);
        device.LocalCameraSession.Open("camera", cvColorVision.TakeImageMode.Measure_Normal, 16);
        var reconnected = Assert.IsType<DeviceCamera.MotorSettingsTarget>(device.CaptureMotorSettingsTarget());
        Assert.Equal((-10, 780000), (reconnected.Minimum, reconnected.Maximum));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReconnectingToSamePortInvalidatesAnOpenSettingsEditor(bool bound) => WithMotor(bound, (device, dao, persisted, _) =>
    {
        var target = Assert.IsType<DeviceCamera.MotorSettingsTarget>(device.CaptureMotorSettingsTarget());
        device.LocalCameraSession.Close(true);
        device.LocalCameraSession.Open("camera", cvColorVision.TakeImageMode.Measure_Normal, 16);
        Assert.Throws<InvalidOperationException>(() => device.SaveMotorTravel(target, 100, 6000));
        Assert.Equal(persisted.Value, dao.GetById(persisted.Id)!.Value);
        Assert.NotNull(device.CaptureMotorSettingsTarget());
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TravelEditorRejectsBusyMotorAndStaleDatabaseLimits(bool bound) => WithMotor(bound, (device, dao, persisted, expected) =>
    {
        var target = Assert.IsType<DeviceCamera.MotorSettingsTarget>(device.CaptureMotorSettingsTarget());
        Assert.Throws<ArgumentException>(() => device.SaveMotorTravel(target, -1, -2));
        device.CameraBackend.BeginLocalCommand();
        try { Assert.Throws<InvalidOperationException>(() => device.SaveMotorTravel(target, 100, 6000)); }
        finally { device.CameraBackend.EndLocalCommand(); }
        Assert.Equal(persisted.Value, dao.GetById(persisted.Id)!.Value);

        var changed = dao.GetById(persisted.Id)!;
        expected["MotorConfig"]!["MaxPosition"] = 5500;
        changed.Value = expected.ToString(Formatting.None);
        dao.Save(changed);
        Assert.Throws<InvalidOperationException>(() => device.SaveMotorTravel(target, 100, 6000));
        Assert.Equal(changed.Value, dao.GetById(persisted.Id)!.Value);
        Assert.Equal((0, 7800), (target.Motor.MinPosition, target.Motor.MaxPosition));
        Assert.False(device.CameraBackend.IsCommandRunning);
    });

    private static void WithMotor(bool bound, Action<DeviceCamera, SysResourceDao, SysResourceModel, JObject> test) => WpfTestHost.Invoke(() =>
    {
        const string motorJson = """
            {"IsUseMotor":true,"eFOCUSCOMMUN":0,"SzComName":"COM42","BaudRate":9600,
             "Run_nSpeed":1,"Run_nAcc":2,"Run_ndec":3,"Home_nAcc":4,"Home_nHighSpeed":5,"Home_nLowSpeed":6,
             "DwTimeOut":5000,"DeviceExtension":{"Value":true}}
            """;
        JObject original = new()
        {
            ["CameraCode"] = string.Empty,
            ["MotorConfig"] = JObject.Parse(motorJson),
            ["DocumentExtension"] = new JObject { ["UpdatedAt"] = "2026-12-08T17:00:00+08:00" }
        };
        string database = Path.Combine(Path.GetTempPath(), $"cv-vid-save-{Guid.NewGuid():N}.db");
        var previousAuthorization = Authorization.Instance;
        var previousConfig = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
            var dao = new SysResourceDao(new LocalTemplateStore(database), () => false);
            SysResourceModel physicalRow = new() { Code = "phy-vid", Type = (int)ServiceTypes.PhyCamera, Value = original.ToString(Formatting.None) };
            JObject logical = (JObject)original.DeepClone();
            if (bound)
            {
                dao.Save(physicalRow);
                logical["CameraCode"] = physicalRow.Code;
            }
            SysResourceModel logicalRow = new() { Code = "camera-vid", Type = (int)ServiceTypes.Camera, Value = logical.ToString(Formatting.None) };
            dao.Save(logicalRow);
            var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
            device.Config = logical.ToObject<ConfigCamera>()!;
            device.Config.Code = logicalRow.Code;
            device.SysResourceModel = logicalRow;
            device.LocalConfigurationResourceDao = dao;
            var backend = new CameraBackendState(true);
            typeof(DeviceCamera).GetField("<CameraBackend>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(device, backend);
            if (bound)
            {
                var physical = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
                physical.Config = original.ToObject<ConfigPhyCamera>()!;
                physical.SysResourceModel = physicalRow;
                device.PhyCamera = physical;
            }
            using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), backend, device.Config,
                motorNative: new LocalCameraMotorTests.FakeMotor());
            typeof(DeviceCamera).GetField("<LocalCameraSession>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(device, session);
            session.Open("camera", cvColorVision.TakeImageMode.Measure_Normal, 16);
            int notifications = 0;
            device.ConfigChanged += (_, _) => notifications++;
            var persisted = bound ? physicalRow : logicalRow;
            test(device, dao, persisted, bound ? original : logical);
            Assert.Equal(0, notifications);
            if (bound) Assert.Equal(logical.ToString(Formatting.None), dao.GetById(logicalRow.Id)!.Value);
        }
        finally
        {
            Authorization.Instance = previousAuthorization;
            TestEnvironment.SetConfig(previousConfig!);
            File.Delete(database);
        }
    });
}
