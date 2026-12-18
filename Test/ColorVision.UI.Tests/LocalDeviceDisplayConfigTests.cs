using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.PG;
using ColorVision.Engine.Services.Devices.Sensor;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Types;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public class LocalDeviceDisplayConfigTests
{
    [Theory]
    [InlineData(ServiceTypes.Camera, "IsAutoOpen")]
    [InlineData(ServiceTypes.Spectrum, "IsAutoOpen")]
    [InlineData(ServiceTypes.SMU, "IsAutoStart")]
    [InlineData(ServiceTypes.Sensor, "IsAutoOpen")]
    [InlineData(ServiceTypes.PG, "IsAutoOpen")]
    [InlineData(ServiceTypes.FilterWheel, "IsAutoOpen")]
    public void NewDeviceResourceDisablesAutoConnect(ServiceTypes serviceType, string field)
    {
        Assert.True(DeviceServiceFactoryRegistry.TryGetFactory(serviceType, out var factory));
        var config = factory!.CreateConfig(new DeviceServiceCreateContext("new-device", "New device", "cmd", "status"));
        Assert.Equal(false, (bool?)JObject.FromObject(config)[field]);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"IsAutoOpen\":false}", false)]
    [InlineData("{\"IsAutoOpen\":true}", true)]
    public void DeviceAutoConnectDefaultsOffAndHonorsSavedValue(string json, bool expected)
    {
        Assert.Equal(expected, ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigCamera>(json).IsAutoOpen);
        Assert.Equal(expected, ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigPG>(json).IsAutoOpen);
        Assert.Equal(expected, ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigSensor>(json).IsAutoOpen);
        Assert.Equal(expected, ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigCfwPort>(json).IsAutoOpen);
    }

    [Fact]
    public void NewPgAndFilterWheelSeedOnlyMissingDisplayConfigs()
    {
        VerifyCreationPreference<DisplayPGConfig>(ServiceTypes.PG, nameof(DisplayPGConfig.UseLocalPG));
        VerifyCreationPreference<DisplayCfwPortConfig>(ServiceTypes.FilterWheel, nameof(DisplayCfwPortConfig.UseLocalCfwPort));
    }

    [Fact]
    public void CameraAcquisitionDraftPersistsEditedPreferencesAndPreservesLiveState()
    {
        WpfTestHost.Invoke(() =>
        {
            string[] editableProperties =
            [
                nameof(DisplayCameraConfig.UseLocalCamera),
                nameof(DisplayCameraConfig.HikCaptureBayerMode),
                nameof(DisplayCameraConfig.UseMotorReadbackForVid),
                nameof(DisplayCameraConfig.UseUniqueAutoFocusPosition),
                nameof(DisplayCameraConfig.FocusFitMode),
                nameof(DisplayCameraConfig.FitScoreTolerancePercent),
                nameof(DisplayCameraConfig.SaveLocalAutoFocusChart),
                nameof(DisplayCameraConfig.LocalAutoFocusChartDirectory)
            ];
            Assert.Equal(editableProperties, CameraAcquisitionSettingsDraft.EditableProperties);

            var manager = new DisplayConfigManager();
            var config = manager.GetDisplayConfig<DisplayCameraConfig>("camera");
            config.LocalAutoFocusChartDirectory = @"C:\FocusResults";
            config.UseHikMvs = false;
            config.HikOutputBgr = false;
            config.SaveLocalCaptureFiles = false;
            var draft = new CameraAcquisitionSettingsDraft(config);
            var legacy = JsonConvert.DeserializeObject<DisplayCameraConfig>("{}")!;
            Assert.Equal(1, legacy.FitScoreTolerancePercent);
            Assert.False(legacy.UseUniqueAutoFocusPosition);
            Assert.False(draft.Settings.UseUniqueAutoFocusPosition);
            Assert.Equal(FocusFitMode.FullRangeQuadratic, legacy.FocusFitMode);
            Assert.Equal(FocusFitMode.FullRangeQuadratic, draft.Settings.FocusFitMode);
            Assert.Equal(1, draft.Settings.FitScoreTolerancePercent);
            Assert.False(draft.Apply(config));
            Assert.Equal(config.LocalAutoFocusChartDirectory, draft.Settings.LocalAutoFocusChartDirectory);
            Assert.Equal(HikBayerQuality.AcceleratedQ2, draft.Settings.HikCaptureBayerMode);

            draft.Settings.UseLocalCamera = false;
            draft.Settings.HikCaptureBayerMode = HikBayerQuality.Fast;
            draft.Settings.UseUniqueAutoFocusPosition = true;
            draft.Settings.FocusFitMode = FocusFitMode.LocalFivePointQuadratic;
            draft.Settings.FitScoreTolerancePercent = 0.5;
            draft.Settings.SaveLocalAutoFocusChart = true;
            draft.Settings.LocalAutoFocusChartDirectory = string.Empty;
            Assert.True(config.UseLocalCamera);
            Assert.False(config.SaveLocalAutoFocusChart);

            config.UseMotorReadbackForVid = false;
            config.TakePictureDelay = 75;

            var beforeFailedSave = JObject.FromObject(config);
            Assert.Throws<InvalidOperationException>(() => draft.Apply(config, () => throw new InvalidOperationException()));
            Assert.True(JToken.DeepEquals(beforeFailedSave, JObject.FromObject(config)));

            Assert.True(draft.Apply(config));
            Assert.Equal(75, config.TakePictureDelay);
            Assert.False(config.UseMotorReadbackForVid);

            var restoredManager = JsonConvert.DeserializeObject<DisplayConfigManager>(JsonConvert.SerializeObject(manager))!;
            var restored = restoredManager.GetDisplayConfig<DisplayCameraConfig>("camera");
            Assert.False(restored.UseLocalCamera);
            Assert.False(restored.UseHikMvs);
            Assert.Equal(HikBayerQuality.Fast, restored.HikCaptureBayerMode);
            Assert.False(restored.HikOutputBgr);
            Assert.False(restored.SaveLocalCaptureFiles);
            Assert.False(restored.UseMotorReadbackForVid);
            Assert.True(restored.UseUniqueAutoFocusPosition);
            Assert.True(LocalCameraMotorTests.Settings().WithCameraPreferences(restored).UseUniqueAutoFocusPosition);
            Assert.False(restoredManager.GetDisplayConfig<DisplayCameraConfig>("other-camera").UseUniqueAutoFocusPosition);
            Assert.Equal(FocusFitMode.LocalFivePointQuadratic, restored.FocusFitMode);
            Assert.Equal(FocusFitMode.LocalFivePointQuadratic, LocalCameraMotorTests.Settings().WithCameraPreferences(restored).FitMode);
            Assert.Equal(FocusFitMode.FullRangeQuadratic, restoredManager.GetDisplayConfig<DisplayCameraConfig>("other-camera").FocusFitMode);
            Assert.Equal(0.5, restored.FitScoreTolerancePercent);
            Assert.Equal(0.5, LocalCameraMotorTests.Settings().WithCameraPreferences(restored).FitScoreTolerancePercent);
            Assert.Equal(1, restoredManager.GetDisplayConfig<DisplayCameraConfig>("other-camera").FitScoreTolerancePercent);
            Assert.True(restored.SaveLocalAutoFocusChart);
            Assert.Empty(restored.LocalAutoFocusChartDirectory);
            Assert.Equal(75, restored.TakePictureDelay);
            Assert.Equal(HikBayerQuality.Fast, new CameraAcquisitionSettingsDraft(restored).Settings.HikCaptureBayerMode);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyHikIpToggleIsIgnoredWithoutChangingOtherCameraPreferences(bool oldValue)
    {
        var json = new JObject { ["AutoAdaptHikCameraIp"] = oldValue, ["UseHikMvs"] = false };
        var config = json.ToObject<DisplayCameraConfig>()!;
        Assert.False(config.UseHikMvs);
        Assert.Null(JObject.FromObject(config)["AutoAdaptHikCameraIp"]);
    }

    [Theory]
    [InlineData("{}", HikBayerQuality.AcceleratedQ2)]
    [InlineData("{\"HikBayerQuality\":3}", HikBayerQuality.AcceleratedQ2)]
    [InlineData("{\"HikBayerQuality\":0}", HikBayerQuality.AcceleratedQ2)]
    [InlineData("{\"HikBayerQuality\":0,\"HikCaptureBayerMode\":3}", HikBayerQuality.OptimalPlus)]
    [InlineData("{\"HikCaptureBayerMode\":5}", HikBayerQuality.AcceleratedQ3)]
    public void HikBayerModeUsesNewPreferenceAndSerializesTheChosenValue(string json, HikBayerQuality expected)
    {
        var config = JsonConvert.DeserializeObject<DisplayCameraConfig>(json)!;
        Assert.Equal(expected, config.HikCaptureBayerMode);
        var saved = JObject.FromObject(config);
        Assert.Null(saved["HikBayerQuality"]);
        Assert.Equal((int)expected, (int?)saved[nameof(DisplayCameraConfig.HikCaptureBayerMode)]);
    }

    [Fact]
    public void CameraEditorShowsBayerChoicesAndDraftLocalFocusPreferences()
    {
        WpfTestHost.Invoke(() =>
        {
            var previousConfig = ConfigService.Instance;
            var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Add(dictionary);
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            try
            {
                using var camera = new DeviceCamera(new SysResourceModel { Id = -2, Code = "camera-focus-visibility", Value = "{}" });
                var window = new EditCamera(camera) { Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    var section = Assert.IsType<StackPanel>(window.FindName("AcquisitionFields"));
                    var fields = section.Children.OfType<DockPanel>().ToDictionary(field => Assert.IsAssignableFrom<PropertyInfo>(field.Tag).Name);
                    Assert.DoesNotContain("AutoAdaptHikCameraIp", fields.Keys);
                    var quality = Assert.Single(fields[nameof(DisplayCameraConfig.HikCaptureBayerMode)].Children.OfType<ComboBox>());
                    var choices = quality.Items.Cast<KeyValuePair<object?, string>>().ToArray();
                    Assert.Equal(6, choices.Length);
                    Assert.Equal(HikBayerQuality.AcceleratedQ2, choices[4].Key);
                    Assert.Equal(HikBayerQuality.AcceleratedQ3, choices[5].Key);
                    Assert.StartsWith("4 - ", choices[4].Value);
                    Assert.StartsWith("5 - ", choices[5].Value);
                    Assert.Equal(HikBayerQuality.AcceleratedQ2, quality.SelectedValue);
                    var toggle = Assert.Single(fields[nameof(DisplayCameraConfig.UseLocalCamera)].Children.OfType<ToggleSwitch>());
                    DockPanel[] focusFields =
                    [
                        fields[nameof(DisplayCameraConfig.UseMotorReadbackForVid)],
                        fields[nameof(DisplayCameraConfig.UseUniqueAutoFocusPosition)],
                        fields[nameof(DisplayCameraConfig.FocusFitMode)],
                        fields[nameof(DisplayCameraConfig.FitScoreTolerancePercent)],
                        fields[nameof(DisplayCameraConfig.SaveLocalAutoFocusChart)],
                        fields[nameof(DisplayCameraConfig.LocalAutoFocusChartDirectory)]
                    ];
                    var binding = toggle.GetBindingExpression(ToggleSwitch.IsCheckedProperty)!;
                    Assert.All(focusFields, field => Assert.Equal(Visibility.Visible, field.Visibility));
                    var unique = Assert.Single(fields[nameof(DisplayCameraConfig.UseUniqueAutoFocusPosition)].Children.OfType<ToggleSwitch>());
                    Assert.False(unique.IsChecked);
                    unique.SetCurrentValue(ToggleSwitch.IsCheckedProperty, true);
                    var uniqueBinding = unique.GetBindingExpression(ToggleSwitch.IsCheckedProperty)!;
                    uniqueBinding.UpdateSource();
                    Assert.True(Assert.IsType<DisplayCameraConfig>(uniqueBinding.DataItem).UseUniqueAutoFocusPosition);
                    Assert.False(camera.DisplayConfig.UseUniqueAutoFocusPosition);
                    var fit = Assert.Single(fields[nameof(DisplayCameraConfig.FocusFitMode)].Children.OfType<ComboBox>());
                    Assert.Equal(2, fit.Items.Count);
                    Assert.Equal(FocusFitMode.FullRangeQuadratic, fit.SelectedValue);
                    fit.SetCurrentValue(ComboBox.SelectedValueProperty, FocusFitMode.LocalFivePointQuadratic);
                    var fitBinding = fit.GetBindingExpression(ComboBox.SelectedValueProperty)!;
                    fitBinding.UpdateSource();
                    Assert.Equal(FocusFitMode.LocalFivePointQuadratic, Assert.IsType<DisplayCameraConfig>(fitBinding.DataItem).FocusFitMode);
                    Assert.Equal(FocusFitMode.FullRangeQuadratic, camera.DisplayConfig.FocusFitMode);
                    var tolerance = Assert.Single(fields[nameof(DisplayCameraConfig.FitScoreTolerancePercent)].Children.OfType<TextBox>());
                    var toleranceBinding = tolerance.GetBindingExpression(TextBox.TextProperty)!;
                    Assert.Equal(1, Assert.IsType<DisplayCameraConfig>(toleranceBinding.DataItem).FitScoreTolerancePercent);
                    tolerance.SetCurrentValue(TextBox.TextProperty, "0");
                    toleranceBinding.UpdateSource();
                    Assert.Equal(0, Assert.IsType<DisplayCameraConfig>(toleranceBinding.DataItem).FitScoreTolerancePercent);
                    Assert.Equal(1, camera.DisplayConfig.FitScoreTolerancePercent);

                    toggle.SetCurrentValue(ToggleSwitch.IsCheckedProperty, false);
                    binding.UpdateSource();
                    Assert.All(focusFields, field => Assert.Equal(Visibility.Collapsed, field.Visibility));
                    Assert.True(camera.DisplayConfig.UseLocalCamera);

                    toggle.SetCurrentValue(ToggleSwitch.IsCheckedProperty, true);
                    binding.UpdateSource();
                    Assert.All(focusFields, field => Assert.Equal(Visibility.Visible, field.Visibility));
                }
                finally { window.Close(); }
            }
            finally
            {
                TestEnvironment.SetConfig(previousConfig);
                foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            }
        });
    }

    private static void VerifyCreationPreference<T>(ServiceTypes serviceType, string propertyName) where T : IDisplayConfig, new()
    {
        var manager = new DisplayConfigManager
        {
            Object = new JObject { ["saved"] = new JObject { [propertyName] = false } }
        };
        var property = TypeDescriptor.GetProperties(typeof(T))[propertyName]!;
        Assert.False(DeviceServiceFactoryRegistry.TryInitializeNewDeviceDisplayConfig(serviceType, "saved", manager));
        Assert.False((bool)property.GetValue(manager.GetDisplayConfig<T>("saved"))!);
        var loadedLegacy = manager.GetDisplayConfig<T>("legacy");
        Assert.False(DeviceServiceFactoryRegistry.TryInitializeNewDeviceDisplayConfig(serviceType, "legacy", manager));
        Assert.False((bool)property.GetValue(loadedLegacy)!);

        Assert.True(DeviceServiceFactoryRegistry.TryInitializeNewDeviceDisplayConfig(serviceType, "new", manager));
        var restored = JsonConvert.DeserializeObject<DisplayConfigManager>(JsonConvert.SerializeObject(manager))!;
        Assert.True((bool)property.GetValue(restored.GetDisplayConfig<T>("new"))!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultsEnableLocalDevicesAndReloadPreservesExplicitChoices(bool? savedChoice)
    {
        VerifyPreference<DisplayCameraConfig>(nameof(DisplayCameraConfig.UseLocalCamera), savedChoice);
        VerifyPreference<DisplayCalibrationConfig>(nameof(DisplayCalibrationConfig.UseLocalCalibration), savedChoice);
        VerifyPreference<DisplaySpectrumConfig>(nameof(DisplaySpectrumConfig.UseLocalSpectrum), savedChoice);
        VerifyPreference<DisplaySMUConfig>(nameof(DisplaySMUConfig.UseLocalSmu), savedChoice);
        VerifyPreference<DisplaySensorConfig>(nameof(DisplaySensorConfig.UseLocalSensor), savedChoice);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalResourceInitializationHonorsSavedPreference(bool? savedChoice)
    {
        WpfTestHost.Invoke(() =>
        {
            var previousConfig = ConfigService.Instance;
            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                foreach (var (kind, propertyName) in new[]
                {
                    ("camera", nameof(DisplayCameraConfig.UseLocalCamera)),
                    ("calibration", nameof(DisplayCalibrationConfig.UseLocalCalibration)),
                    ("spectrum", nameof(DisplaySpectrumConfig.UseLocalSpectrum)),
                    ("smu", nameof(DisplaySMUConfig.UseLocalSmu)),
                    ("sensor", nameof(DisplaySensorConfig.UseLocalSensor))
                })
                {
                    var resource = new SysResourceModel { Id = -2, Code = $"local-default-{kind}", Value = "{}" };
                    DisplayConfigManager.Instance.Object[resource.Code] = savedChoice.HasValue
                        ? new JObject { [propertyName] = savedChoice.Value } : new JObject();
                    using DeviceService device = kind switch
                    {
                        "camera" => new DeviceCamera(resource),
                        "calibration" => new DeviceCalibration(resource),
                        "spectrum" => new DeviceSpectrum(resource),
                        "smu" => new DeviceSMU(resource),
                        "sensor" => new DeviceSensor(resource),
                        _ => throw new ArgumentException(kind)
                    };
                    bool usesLocal = device switch
                    {
                        DeviceCamera camera => camera.CameraBackend.OpensLocally,
                        DeviceCalibration calibration => calibration.DisplayConfig.UseLocalCalibration,
                        DeviceSpectrum spectrum => spectrum.SpectrumBackend.OpensLocally,
                        DeviceSMU smu => smu.SmuBackend.OpensLocally,
                        DeviceSensor sensor => sensor.SensorBackend.OpensLocally,
                        _ => throw new ArgumentException(kind)
                    };
                    Assert.Equal(savedChoice ?? true, usesLocal);
                }
            }
            finally { TestEnvironment.SetConfig(previousConfig); }
        });
    }

    private static void VerifyPreference<T>(string propertyName, bool? savedChoice) where T : IDisplayConfig, new()
    {
        var property = TypeDescriptor.GetProperties(typeof(T))[propertyName]!;
        var manager = new DisplayConfigManager
        {
            Object = new JObject
            {
                ["saved"] = savedChoice.HasValue ? new JObject { [propertyName] = savedChoice.Value } : new JObject()
            }
        };

        Assert.True((bool)property.GetValue(manager.GetDisplayConfig<T>("new"))!);
        var config = manager.GetDisplayConfig<T>("saved");
        Assert.Equal(savedChoice ?? true, (bool)property.GetValue(config)!);

        var restored = JsonConvert.DeserializeObject<DisplayConfigManager>(JsonConvert.SerializeObject(manager))!;
        Assert.Equal(savedChoice ?? true, (bool)property.GetValue(restored.GetDisplayConfig<T>("saved"))!);

        property.SetValue(config, false);
        restored = JsonConvert.DeserializeObject<DisplayConfigManager>(JsonConvert.SerializeObject(manager))!;
        Assert.False((bool)property.GetValue(restored.GetDisplayConfig<T>("saved"))!);
    }
}
