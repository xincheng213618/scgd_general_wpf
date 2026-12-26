using ColorVision.Engine;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Configs;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using Newtonsoft.Json.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class LocalAutoConnectTests
{
    [Fact]
    public Task ServiceFlagsNeverOpenTheLocalCameraOrSpectrumAndBusyDevicesStayUntouched() => WpfTestHost.Invoke(async () =>
    {
        // Invalid bindings terminate in configuration validation, before a driver can enumerate or open hardware.
        _ = ServiceManager.GetInstance();
        using var camera = new DeviceCamera(new() { Id = -2, Code = "startup-camera-" + Guid.NewGuid(), Value = "{}" });
        using var spectrum = new DeviceSpectrum(new() { Id = -3, Code = "startup-spectrum-" + Guid.NewGuid(), Value = "{}" });
        camera.Config.CameraCode = "missing-physical-camera";
        spectrum.Config.SN = "";
        camera.Config.IsAutoOpen = spectrum.Config.IsAutoOpen = true;
        ILocalAutoConnect cameraStartup = camera, spectrumStartup = spectrum;
        Assert.Null(cameraStartup.TryConnectAtStartup());
        Assert.Null(spectrumStartup.TryConnectAtStartup());
        camera.DisplayConfig.LocalAutoConnect = spectrum.DisplayConfig.LocalAutoConnect = true;
        camera.CameraBackend.ObserveService(DeviceStatusType.Opened);
        spectrum.SpectrumBackend.ObserveService(DeviceStatusType.Busy);
        Assert.Null(cameraStartup.TryConnectAtStartup());
        Assert.Null(spectrumStartup.TryConnectAtStartup());
        camera.CameraBackend.ObserveService(DeviceStatusType.Closed);
        spectrum.SpectrumBackend.ObserveService(DeviceStatusType.Closed);
        camera.CameraBackend.BeginLocalOpen(video: true);
        spectrum.SpectrumBackend.BeginLocalCommand();
        Assert.Null(cameraStartup.TryConnectAtStartup());
        Assert.Null(spectrumStartup.TryConnectAtStartup());
        camera.CameraBackend.EndVideo();
        spectrum.SpectrumBackend.EndLocalCommand();
        camera.Config.IsAutoOpen = spectrum.Config.IsAutoOpen = false;
        var cameraOpen = cameraStartup.TryConnectAtStartup();
        var spectrumOpen = spectrumStartup.TryConnectAtStartup();
        Assert.NotNull(cameraOpen);
        Assert.NotNull(spectrumOpen);
        Assert.Null(cameraStartup.TryConnectAtStartup());
        Assert.Null(spectrumStartup.TryConnectAtStartup());
        foreach (var record in new[] { cameraOpen, spectrumOpen })
        {
            Assert.Equal("Open", record.MsgSend.EventName);
            Assert.Equal(MsgRecordState.Fail, await record.LegacyNotificationCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(EngineLocalization.Get("Camera_LocalBindingUnavailable"), cameraOpen.MsgReturn.Message);
        Assert.Contains("SN", spectrumOpen.MsgReturn.Message);
        Assert.False(camera.CameraBackend.LocalOwned);
        Assert.False(spectrum.SpectrumBackend.LocalOwned);
    });

    [Fact]
    public void EditingLocalStartupPreservesServiceValuesAndRoundTripsPerDevice() => WpfTestHost.Invoke(() =>
    {
        var local = new DisplayConfigManager { Object = JObject.Parse("""{"camera":{"UseLocalCamera":true},"wheel":{"UseLocalCfwPort":true},"spectrum":{},"smu":{}}""") };
        var camera = local.GetDisplayConfig<DisplayCameraConfig>("camera");
        var wheel = local.GetDisplayConfig<DisplayCfwPortConfig>("wheel");
        var spectrum = local.GetDisplayConfig<DisplaySpectrumConfig>("spectrum");
        var smu = local.GetDisplayConfig<DisplaySMUConfig>("smu");
        var wheelService = new ConfigCfwPort { IsAutoOpen = true };
        var spectrumService = new ConfigSpectrum { IsAutoOpen = true };
        var smuService = new ConfigSMU { IsAutoStart = true, DevName = "COM13" };
        var cameraDraft = new CameraAcquisitionSettingsDraft(camera);
        var wheelDraft = CfwPortConfigurationDraft.From(wheelService, wheel);
        var spectrumDraft = new SpectrumConfigurationDraft(spectrumService, spectrum);
        var smuDraft = new SmuConfigurationDraft(smuService, smu);

        cameraDraft.Settings.LocalAutoConnect = true;
        wheelDraft.LocalAutoConnect = true;
        spectrumDraft.DisplayConfig.LocalAutoConnect = true;
        smuDraft.DisplayConfig.LocalAutoConnect = true;
        Assert.False(camera.LocalAutoConnect);
        Assert.False(wheel.LocalAutoConnect);
        Assert.False(spectrum.LocalAutoConnect);
        Assert.False(smu.LocalAutoConnect);
        Assert.True(cameraDraft.Apply(camera));
        Assert.Equal((false, true), wheelDraft.Apply(wheelService, wheel));
        Assert.True(spectrumDraft.TryApply(spectrumService, out var error, spectrum), error);
        Assert.False(spectrumDraft.ServiceSettingsChanged);
        Assert.True(spectrumDraft.DisplaySettingsChanged);
        Assert.True(smuDraft.TryApply(smuService, smu, out error), error);
        Assert.False(smuDraft.ServiceSettingsChanged);
        Assert.True(smuDraft.DisplaySettingsChanged);
        Assert.True(wheelService.IsAutoOpen && spectrumService.IsAutoOpen && smuService.IsAutoStart);
        Assert.Null(JObject.FromObject(wheelDraft)["LocalAutoConnect"]);

        var reloaded = JObject.FromObject(local).ToObject<DisplayConfigManager>()!;
        Assert.True(new CameraAcquisitionSettingsDraft(reloaded.GetDisplayConfig<DisplayCameraConfig>("camera")).Settings.LocalAutoConnect);
        Assert.True(CfwPortConfigurationDraft.From(wheelService, reloaded.GetDisplayConfig<DisplayCfwPortConfig>("wheel")).LocalAutoConnect);
        Assert.True(new SpectrumConfigurationDraft(spectrumService, reloaded.GetDisplayConfig<DisplaySpectrumConfig>("spectrum")).DisplayConfig.LocalAutoConnect);
        Assert.True(new SmuConfigurationDraft(smuService, reloaded.GetDisplayConfig<DisplaySMUConfig>("smu")).DisplayConfig.LocalAutoConnect);
        Assert.False(reloaded.GetDisplayConfig<DisplayCameraConfig>("another-camera").LocalAutoConnect);
    });

    [Fact]
    public Task EachEditorShowsOnlyTheCurrentModesSwitchAndKeepsBothValues() => WpfTestHost.Invoke(async () =>
    {
        var previous = ConfigService.Instance;
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var dictionary in theme) resources.Add(dictionary);
            using var camera = new DeviceCamera(new SysResourceModel { Id = -2, Code = "startup-camera", Value = "{}" });
            using var wheel = new DeviceCfwPort(new SysResourceModel { Id = -3, Code = "startup-wheel", Value = "{}" });
            camera.Config.IsAutoOpen = true;
            wheel.Config.IsAutoOpen = true;
            await AssertSwitches(new EditCamera(camera), nameof(DisplayCameraConfig.UseLocalCamera));
            await AssertSwitches(new EditCfwPort(wheel), nameof(DisplayCfwPortConfig.UseLocalCfwPort));
            await AssertSwitches(new EditSpectrum(new ConfigSpectrum { IsAutoOpen = true }, new()), nameof(DisplaySpectrumConfig.UseLocalSpectrum));
            await AssertSwitches(new EditSMU(new ConfigSMU { IsAutoStart = true }, new()), nameof(DisplaySMUConfig.UseLocalSmu));
            Assert.True(camera.Config.IsAutoOpen);
            Assert.True(wheel.Config.IsAutoOpen);
        }
        finally
        {
            foreach (var dictionary in theme) resources.Remove(dictionary);
            TestEnvironment.SetConfig(previous);
        }
    });

    private static async Task AssertSwitches(Window editor, string modeName)
    {
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var toggles = Descendants(editor).OfType<ToggleSwitch>().ToArray();
            ToggleSwitch Find(string property) => Assert.Single(toggles, control =>
                control.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path == property);
            var mode = Find(modeName);
            var local = Find("LocalAutoConnect");
            var service = Find(modeName == nameof(DisplaySMUConfig.UseLocalSmu) ? "IsAutoStart" : "IsAutoOpen");
            Assert.Equal(EngineLocalization.Get("AutoConnect"), Label(local));
            Assert.Equal(EngineLocalization.Get("ServiceAutoConnect"), Label(service));
            if (editor is EditCamera)
            {
                Assert.Equal(Label(local), AutomationProperties.GetName(local));
                Assert.Equal(Label(service), AutomationProperties.GetName(service));
            }
            Assert.False(local.IsChecked);
            Assert.True(service.IsChecked);
            Assert.Equal(mode.IsChecked, Shown(local));
            Assert.NotEqual(mode.IsChecked, Shown(service));
            mode.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert.True(Shown(local));
            Assert.False(Shown(service));
            local.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            mode.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            Assert.True(Shown(service));
            Assert.False(Shown(local));
            service.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            mode.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert.True(Shown(local));
            Assert.True(local.IsChecked);
            Assert.False(service.IsChecked);
        }
        finally { editor.Close(); }

        static string Label(ToggleSwitch control) => ((DockPanel)control.Parent).Children.OfType<TextBlock>().Single().Text;
        static bool Shown(FrameworkElement element)
        {
            for (var parent = element.Parent as Panel; parent != null; parent = parent.Parent as Panel)
                if (parent.Visibility != Visibility.Visible) return false;
            return element.Visibility == Visibility.Visible;
        }

        static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }
    }
}
