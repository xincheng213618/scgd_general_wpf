using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Calibration;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.Types;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Tests;
using Newtonsoft.Json.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace Spectrum.Tests;

public sealed class SpectrumConfigurationDraftTests
{
    [Theory]
    [InlineData("0", false, "")]
    [InlineData("3", true, "COM3")]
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
    [InlineData("COM-1")]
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
    [InlineData("COM3", "3")]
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
    public void CalibrationEditorUsesTheRegisteredWheelsHolesAndUpdatesOnlyTheSelectedAttenuation()
    {
        WithCalibrationEditorTheme(() =>
        {
            const string newWheel = "ND.SparseWheel";
            const string savedWheel = "SAVED-WHEEL";
            var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
            camera.SysResourceModel = new SysResourceModel { Code = "PHY.CFW.SPECTRUM" };
            camera.Config = new ConfigPhyCamera();
            camera.Config.FilterWheelConfig.HoleMapping = [
                new HoleMap { HoleIndex = 2, HoleName = "ND64" },
                new HoleMap { HoleIndex = 5, HoleName = "ND1000" }];

            var cameraManagerField = typeof(PhyCameraManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previousCameraManager = cameraManagerField.GetValue(null);
            var cameraManager = (PhyCameraManager)RuntimeHelpers.GetUninitializedObject(typeof(PhyCameraManager));
            cameraManager.PhyCameras = [camera];
            var services = ServiceManager.GetInstance();
            var previousDevices = services.DeviceServices;
            var wheel = (DeviceCfwPort)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCfwPort));
            wheel.SysResourceModel = new SysResourceModel { Code = newWheel, Name = "Sparse wheel" };
            wheel.Config = new ConfigCfwPort { SN = camera.Code, Ports = 6 };
            try
            {
                cameraManagerField.SetValue(null, cameraManager);
                services.DeviceServices = [wheel];
                var config = new ConfigSpectrum { WavelengthFile = "original-wave.dat", MaguideFile = "original-mag.dat" };
                config.EnsureCalibrationGroups();
                config.CalibrationGroups.Add(new SpectrumCalibrationGroup
                {
                    GroupName = "ND1000", NDHoleIndex = 5, WavelengthFile = "nd1000-wave.dat", MaguideFile = "nd1000-mag.dat"
                });
                config.NDConfig.IsBingNDDevice = true;
                config.NDConfig.NDBindDeviceCode = savedWheel;
                config.NDConfig.LocalNDRates = new Dictionary<int, int> { [5] = 1000 };

                var editor = new EditSpectrum(config, new DisplaySpectrumConfig { UseLocalSpectrum = false });
                try
                {
                    Assert.Null(editor.FindName("NdTab"));
                    Assert.Null(editor.FindName("AdvancedButton"));
                    Assert.IsType<Button>(editor.FindName("ManageCalibrationGroupsButton"));
                    var connection = Assert.IsAssignableFrom<FrameworkElement>(editor.FindName("ConnectionFields"));
                    string[] propertyNames = PropertyFields(connection).Select(field => ((PropertyInfo)field.Tag).Name).ToArray();
                    Assert.Contains(nameof(ConfigSpectrum.SpectrometerType), propertyNames);
                    Assert.Contains(nameof(ConfigSpectrum.IsAutoOpen), propertyNames);
                    int localModeIndex = Array.IndexOf(propertyNames, nameof(DisplaySpectrumConfig.UseLocalSpectrum));
                    Assert.True(localModeIndex >= 0);
                    Assert.Equal(localModeIndex + 1, Array.IndexOf(propertyNames, nameof(DisplaySpectrumConfig.IsLuminousFluxMode)));

                    var fluxFactorField = Assert.Single(PropertyFields(connection),
                        field => ((PropertyInfo)field.Tag).Name == nameof(DisplaySpectrumConfig.Divisor));
                    var fluxFactorEditor = Assert.Single(VisualDescendants(fluxFactorField).OfType<TextBox>());
                    var factorBinding = fluxFactorEditor.GetBindingExpression(TextBox.TextProperty)?.ParentBinding;
                    Assert.NotNull(factorBinding);
                    Assert.Same(editor.Draft.DisplayConfig, factorBinding.Source);
                    Assert.Equal(nameof(DisplaySpectrumConfig.Divisor), factorBinding.Path.Path);
                    editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Visibility.Collapsed, fluxFactorField.Visibility);
                    editor.Draft.DisplayConfig.IsLuminousFluxMode = true;
                    editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Visibility.Visible, fluxFactorField.Visibility);
                    editor.Draft.DisplayConfig.IsLuminousFluxMode = false;
                    editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Visibility.Collapsed, fluxFactorField.Visibility);
                    var acquisition = Assert.IsAssignableFrom<FrameworkElement>(editor.FindName("AcquisitionFields"));
                    Assert.DoesNotContain(PropertyFields(acquisition),
                        field => ((PropertyInfo)field.Tag).DeclaringType == typeof(DisplaySpectrumConfig));
                    editor.Draft.DisplayConfig.UseLocalSpectrum = true;

                    var window = ShowCalibrationEditor(editor.EditConfig);
                    try { EditGroup(window); }
                    finally { window.Close(); }
                    Assert.Equal("Default", editor.EditConfig.ActiveCalibrationGroupName);
                    Assert.Equal("original-wave.dat", editor.EditConfig.WavelengthFile);
                    Assert.Equal(savedWheel, editor.EditConfig.NDConfig.NDBindDeviceCode);
                    Assert.Equal(5, Assert.Single(editor.EditConfig.NDConfig.LocalNDRates!).Key);
                    Assert.False(editor.EditConfig.NDConfig.IsNDPort);

                    window = ShowCalibrationEditor(editor.EditConfig);
                    try
                    {
                        EditGroup(window);
                        Assert.True(window.TrySaveChanges(out string error), error);
                    }
                    finally { window.Close(); }

                    Assert.Equal("ND2", editor.EditConfig.ActiveCalibrationGroupName);
                    Assert.Equal("new-wave.dat", editor.EditConfig.WavelengthFile);
                    Assert.Equal("new-mag.dat", editor.EditConfig.MaguideFile);
                    Assert.Equal(newWheel, editor.EditConfig.NDConfig.NDBindDeviceCode);
                    Assert.True(editor.EditConfig.NDConfig.IsBingNDDevice);
                    Assert.Equal("Default", config.ActiveCalibrationGroupName);
                    Assert.Equal(savedWheel, config.NDConfig.NDBindDeviceCode);
                    Assert.True(editor.Draft.TryApply(config, out string applyError), applyError);
                    Assert.Equal("ND2", config.ActiveCalibrationGroupName);
                    Assert.Equal(2, config.ActiveCalibrationGroup.NDHoleIndex);
                    Assert.True(config.NDConfig.IsNDPort);
                    Assert.Equal(newWheel, config.NDConfig.NDBindDeviceCode);
                    var rates = Assert.IsType<Dictionary<int, int>>(config.NDConfig.LocalNDRates);
                    Assert.Equal(new[] { 2, 5 }, rates.Keys.Order());
                    Assert.Equal(64, rates[2]);
                    Assert.Equal(1000, rates[5]);
                }
                finally { editor.Close(); }
            }
            finally
            {
                services.DeviceServices = previousDevices;
                cameraManagerField.SetValue(null, previousCameraManager);
            }

            static void EditGroup(SpectrumCalibrationGroupWindow window)
            {
                Assert.Null(window.FindName("NdRateInputs"));
                Assert.Null(window.FindName("DirectConnectionFields"));
                Assert.Null(window.FindName("ComboBoxDirectPortCount"));
                var wheelChoice = Assert.IsType<ComboBox>(window.FindName("ComboBoxCfwService"));
                var holes = Assert.IsType<ComboBox>(window.FindName("ComboBoxNDHole"));
                var enabled = Assert.IsType<CheckBox>(window.FindName("LocalNdEnabled"));
                var rate = Assert.IsType<TextBox>(window.FindName("NdAttenuationInput"));
                Assert.Single(holes.Items);

                wheelChoice.SelectedValue = newWheel;
                Assert.True(enabled.IsEnabled);
                Assert.False(rate.IsVisible);
                Assert.Equal(3, holes.Items.Count);
                holes.SelectedIndex = 2;
                Assert.Equal(5, holes.SelectedValue);
                Assert.False(window.TrySaveChanges(out string duplicateHoleError));
                Assert.NotEmpty(duplicateHoleError);
                holes.SelectedIndex = 0;
                enabled.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                Assert.False(rate.IsVisible);
                holes.SelectedIndex = 1;
                Assert.Equal(2, holes.SelectedValue);
                Assert.True(rate.IsVisible);
                rate.SetCurrentValue(TextBox.TextProperty, "64");

                var groups = Assert.IsType<ComboBox>(window.FindName("ComboBoxGroups"));
                var selected = Assert.IsType<SpectrumCalibrationGroup>(groups.SelectedItem);
                Assert.Equal(2, selected.NDHoleIndex);
                selected.GroupName = "ND2";
                selected.WavelengthFile = "new-wave.dat";
                selected.MaguideFile = "new-mag.dat";
            }
        });
    }

    [Fact]
    public void AddAndRenameCalibrationGroupsUseValidatedNamesAndKeepChangesInTheDraft()
    {
        WithCalibrationEditorTheme(() =>
        {
            var config = new ConfigSpectrum();
            config.EnsureCalibrationGroups();
            var draft = new SpectrumConfigurationDraft(config);
            var window = ShowCalibrationEditor(draft.Config);
            try
            {
                var groups = Assert.IsType<ComboBox>(window.FindName("ComboBoxGroups"));
                EditName(window, "BtnAddGroup", "   ", "  Custom ND  ");
                Assert.Equal("Custom ND", Assert.IsType<SpectrumCalibrationGroup>(groups.SelectedItem).GroupName);
                Assert.Single(draft.Config.CalibrationGroups);

                EditName(window, "BtnRenameGroup", "  dEfAuLt  ", "  Renamed ND  ", "Custom ND");
                Assert.Equal("Renamed ND", Assert.IsType<SpectrumCalibrationGroup>(groups.SelectedItem).GroupName);
                Assert.Single(draft.Config.CalibrationGroups);
                Assert.True(window.TrySaveChanges(out string saveError), saveError);
                Assert.Equal("Renamed ND", draft.Config.ActiveCalibrationGroupName);
                Assert.Equal("Default", Assert.Single(config.CalibrationGroups).GroupName);
                Assert.True(draft.TryApply(config, out string applyError), applyError);
                Assert.Equal(new[] { "Default", "Renamed ND" }, config.CalibrationGroups.Select(group => group.GroupName));
                Assert.Equal("Renamed ND", config.ActiveCalibrationGroupName);
            }
            finally { window.Close(); }
        });

        static void EditName(Window owner, string buttonName, string invalid, string valid, string? initial = null)
        {
            var open = Assert.IsType<Button>(owner.FindName(buttonName));
            var interaction = owner.Dispatcher.InvokeAsync(() =>
            {
                var dialogs = owner.OwnedWindows.Cast<Window>().ToArray();
                try
                {
                    var dialog = Assert.Single(dialogs);
                    var children = Descendants(dialog).ToArray();
                    var input = Assert.Single(children.OfType<TextBox>());
                    var error = Assert.Single(children.OfType<TextBlock>(), text => text.Name == "NameError");
                    var confirm = Assert.Single(children.OfType<Button>(), button => button.IsDefault);
                    if (initial != null) Assert.Equal(initial, input.Text);

                    input.Text = invalid;
                    Click(confirm);
                    Assert.True(dialog.IsVisible);
                    Assert.Equal(Visibility.Visible, error.Visibility);

                    input.Text = valid;
                    Click(confirm);
                    Assert.False(dialog.IsVisible);
                }
                finally
                {
                    foreach (var dialog in dialogs.Where(dialog => dialog.IsVisible)) dialog.Close();
                }
            }, DispatcherPriority.ApplicationIdle);
            Click(open);
            owner.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            interaction.Task.GetAwaiter().GetResult();
        }

        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }
    }

    [Fact]
    public void CalibrationEditorShowsFileNamesAndKeepsTheCompletePaths()
    {
        WithCalibrationEditorTheme(() =>
        {
            const string wavelengthPath = @"D:\Calibration library\Optical measurement equipment\Spectrum baseline setup\Archived calibration data\wavelength.dat";
            const string magnitudePath = @"D:\Calibration library\Optical measurement equipment\Spectrum baseline setup\Filter wheel calibrations\amplitude.dat";
            var config = new ConfigSpectrum { WavelengthFile = wavelengthPath, MaguideFile = magnitudePath };

            var window = ShowCalibrationEditor(config);
            try
            {
                window.UpdateLayout();

                AssertFilePreview(window, "WavelengthFileInput", wavelengthPath, "wavelength.dat");
                AssertFilePreview(window, "MagnitudeFileInput", magnitudePath, "amplitude.dat");
                Assert.True(window.TrySaveChanges(out string error), error);
                Assert.Equal(wavelengthPath, config.WavelengthFile);
                Assert.Equal(magnitudePath, config.MaguideFile);
            }
            finally { window.Close(); }
        });

        static void AssertFilePreview(Window window, string fieldName, string path, string fileName)
        {
            var field = Assert.IsAssignableFrom<TextBox>(window.FindName(fieldName));
            Assert.Equal(path, field.Text);
            Assert.Equal(path, field.ToolTip);

            var caption = Assert.Single(VisualDescendants(window).OfType<TextBlock>(),
                label => label.IsVisible && label.Text == fileName);
            Rect fieldBounds = field.TransformToAncestor(window).TransformBounds(new Rect(field.RenderSize));
            Rect captionBounds = caption.TransformToAncestor(window).TransformBounds(new Rect(caption.RenderSize));
            Assert.True(captionBounds.IntersectsWith(fieldBounds));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CalibrationSavePreservesTheConfiguredDirectWheel(bool disableAutoSwitch)
    {
        WithCalibrationEditorTheme(() =>
        {
            var config = new ConfigSpectrum { WavelengthFile = "original-wave.dat", MaguideFile = "original-mag.dat" };
            config.EnsureCalibrationGroups();
            config.ActiveCalibrationGroup.NDHoleIndex = 8;
            config.NDConfig.IsNDPort = true;
            config.NDConfig.IsBingNDDevice = false;
            config.NDConfig.SzComName = "COM5";
            config.NDConfig.BaudRate = 19200;
            config.NDConfig.LocalNDPortCount = 12;
            config.NDConfig.DarkNDPort = 1;
            config.NDConfig.EnableResetND = true;
            config.NDConfig.LocalNDRates = new Dictionary<int, int> { [8] = 256 };
            JObject originalNd = JObject.FromObject(config.NDConfig);

            var window = ShowCalibrationEditor(config);
            try
            {
                var groups = Assert.IsType<ComboBox>(window.FindName("ComboBoxGroups"));
                var group = Assert.IsType<SpectrumCalibrationGroup>(groups.SelectedItem);
                var holes = Assert.IsType<ComboBox>(window.FindName("ComboBoxNDHole"));
                Assert.Equal(8, holes.SelectedValue);
                if (disableAutoSwitch)
                {
                    var enabled = Assert.IsType<CheckBox>(window.FindName("LocalNdEnabled"));
                    enabled.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                }
                group.MaguideFile = "new-mag.dat";
                Assert.True(window.TrySaveChanges(out string error), error);
                Assert.Equal("new-mag.dat", config.MaguideFile);
                if (disableAutoSwitch)
                {
                    originalNd[nameof(NDConfig.IsNDPort)] = false;
                    Assert.True(config.NDConfig.HasConfiguredWheel);
                }
                Assert.True(JToken.DeepEquals(originalNd, JObject.FromObject(config.NDConfig)));
            }
            finally { window.Close(); }
        });
    }

    private static IEnumerable<FrameworkElement> PropertyFields(DependencyObject parent)
        => VisualDescendants(parent).OfType<FrameworkElement>().Where(element => element.Tag is PropertyInfo);

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            yield return child;

            foreach (DependencyObject descendant in VisualDescendants(child))
                yield return descendant;
        }
    }

    private static SpectrumCalibrationGroupWindow ShowCalibrationEditor(ConfigSpectrum config)
    {
        var window = new SpectrumCalibrationGroupWindow(config, opensLocally: true)
        {
            Left = -10000, Top = -10000, ShowInTaskbar = false, ShowActivated = false,
        };
        window.Show();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        return window;
    }

    private static void WithCalibrationEditorTheme(Action action)
    {
        WpfTestHost.Invoke(() =>
        {
            ResourceDictionary[] dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Add(dictionary);
            try { action(); }
            finally
            {
                foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            }
        });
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
    [InlineData(-0.5d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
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

        var config = factory!.CreateConfig(new DeviceServiceCreateContext("DEV.Spectrum.1", "Spectrum", "send", "receive"));
        DeviceCreationDraft.Apply(config, draft.CaptureChanges());
        var saved = JObject.FromObject(config);
        Assert.Equal("7", (string?)saved["ComPort"]);
        Assert.Equal("b", (string?)saved["ShutterCfg"]!["OpenCmd"]);
        Assert.Equal("a", (string?)saved["ShutterCfg"]!["CloseCmd"]);
    }

    [Theory]
    [InlineData("{}", "a", "b")]
    [InlineData("""{"ShutterCfg":null}""", "a", "b")]
    [InlineData("""{"ShutterCfg":{}}""", "a", "b")]
    [InlineData("""{"ShutterCfg":{"OpenCmd":"a","CloseCmd":"b"}}""", "a", "b")]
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
    public void LocalShutterReverseAppearsBetweenShutterModeAndConnectionFields()
    {
        WithCalibrationEditorTheme(() =>
        {
            var display = new DisplaySpectrumConfig { UseLocalSpectrum = true };
            var config = new ConfigSpectrum { IsShutterEnable = true };
            config.ShutterCfg.OpenCmd = "b";
            config.ShutterCfg.CloseCmd = "a";
            var editor = new EditSpectrum(config, display);
            try
            {
                var modeFields = Assert.IsAssignableFrom<FrameworkElement>(editor.FindName("ShutterModeFields"));
                var wheelFields = Assert.IsAssignableFrom<FrameworkElement>(editor.FindName("ShutterWheelFields"));
                var serialFields = Assert.IsAssignableFrom<FrameworkElement>(editor.FindName("SerialShutterFields"));
                var reverseFields = Assert.IsAssignableFrom<FrameworkElement>(editor.FindName("ReverseShutterFields"));
                var connectionFields = Assert.IsAssignableFrom<FrameworkElement>(editor.FindName("ShutterConnectionFields"));
                var commandFields = Assert.IsAssignableFrom<FrameworkElement>(editor.FindName("ServiceShutterCommandFields"));
                Assert.Equal(new[] { nameof(ShutterConfig.CloseCmd), nameof(ShutterConfig.OpenCmd) },
                    PropertyFields(commandFields).Select(field => ((PropertyInfo)field.Tag).Name).Order());

                var toggle = Assert.Single(VisualDescendants(reverseFields).OfType<ToggleButton>());
                var binding = toggle.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding;
                Assert.NotNull(binding);
                Assert.Same(editor.Draft.DisplayConfig, binding.Source);
                Assert.Equal(nameof(DisplaySpectrumConfig.ReverseLocalShutter), binding.Path.Path);

                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(Visibility.Visible, serialFields.Visibility);
                Assert.Equal(Visibility.Visible, reverseFields.Visibility);
                Assert.Equal(Visibility.Collapsed, commandFields.Visibility);

                var shutterTab = Assert.IsAssignableFrom<ListBoxItem>(editor.FindName("ShutterTab"));
                shutterTab.IsSelected = true;
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var content = Assert.IsAssignableFrom<FrameworkElement>(editor.Content);
                content.Measure(new Size(editor.Width, editor.Height));
                content.Arrange(new Rect(0, 0, editor.Width, editor.Height));
                double modeTop = modeFields.TranslatePoint(new Point(), content).Y;
                double reverseTop = reverseFields.TranslatePoint(new Point(), content).Y;
                double connectionTop = connectionFields.TranslatePoint(new Point(), content).Y;
                Assert.True(modeTop < reverseTop && reverseTop < connectionTop);

                toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.True(editor.Draft.DisplayConfig.ReverseLocalShutter);
                Assert.False(display.ReverseLocalShutter);

                editor.Draft.DisplayConfig.UseLocalSpectrum = false;
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(Visibility.Collapsed, reverseFields.Visibility);
                Assert.Equal(Visibility.Visible, commandFields.Visibility);

                editor.EditConfig.ShutterCfg.UseFilterWheel = true;
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(Visibility.Collapsed, serialFields.Visibility);
                Assert.Equal(Visibility.Visible, wheelFields.Visibility);

                editor.Draft.DisplayConfig.UseLocalSpectrum = true;
                editor.EditConfig.ShutterCfg.UseFilterWheel = false;
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(Visibility.Visible, reverseFields.Visibility);
                Assert.Equal(Visibility.Collapsed, wheelFields.Visibility);
                Assert.Equal(Visibility.Collapsed, commandFields.Visibility);
                Assert.True(editor.Draft.DisplayConfig.ReverseLocalShutter);
                Assert.Equal("b", editor.EditConfig.ShutterCfg.OpenCmd);
                Assert.Equal("a", editor.EditConfig.ShutterCfg.CloseCmd);
            }
            finally { editor.Close(); }
        });
    }

    [Fact]
    public void LocalShutterCheckIsOnlyVisibleForAnEnabledSerialShutter()
    {
        WithCalibrationEditorTheme(() =>
        {
            var previousConfig = ConfigService.Instance;
            ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
            try
            {
                var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
                device.SysResourceModel = new SysResourceModel { Code = "spectrum-shutter-check" };
                device.Config = new ConfigSpectrum { Code = device.Code };
                var window = new LocalSpectrumWindow(device);
                try
                {
                    var button = Assert.IsType<Button>(window.FindName("CheckShutterButton"));
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Visibility.Collapsed, button.Visibility);

                    device.Config.IsShutterEnable = true;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Visibility.Visible, button.Visibility);

                    device.Config.ShutterCfg.UseFilterWheel = true;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Visibility.Collapsed, button.Visibility);
                }
                finally { window.Close(); }
            }
            finally { ConfigService.SetInstance(previousConfig); }
        });
    }

    [Fact]
    public void LocalSerialShutterReverseRoundTripsOnlyInDisplaySettings()
    {
        var config = new ConfigSpectrum { IsShutterEnable = true };
        config.ShutterCfg.OpenCmd = "b";
        config.ShutterCfg.CloseCmd = "a";
        var originalConfig = JObject.FromObject(config);
        var display = new DisplaySpectrumConfig { UseLocalSpectrum = true };
        var draft = new SpectrumConfigurationDraft(config, display);
        draft.DisplayConfig.ReverseLocalShutter = true;
        Assert.False(display.ReverseLocalShutter);
        Assert.True(draft.TryApply(config, out _, display));
        Assert.True(draft.DisplaySettingsChanged);
        Assert.False(draft.ServiceSettingsChanged);
        var servicePayload = JObject.FromObject(config);
        Assert.True(JToken.DeepEquals(originalConfig, servicePayload));
        Assert.Null(servicePayload["ShutterCfg"]!["ReverseLocalShutter"]);

        var restored = JObject.FromObject(display).ToObject<DisplaySpectrumConfig>()!;
        Assert.True(restored.ReverseLocalShutter);
        var reopened = new SpectrumConfigurationDraft(config, restored);
        Assert.True(reopened.DisplayConfig.ReverseLocalShutter);
        reopened.DisplayConfig.ReverseLocalShutter = false;
        Assert.True(reopened.TryApply(config, out _, restored));
        Assert.False(restored.ReverseLocalShutter);
        Assert.False(reopened.ServiceSettingsChanged);
        Assert.True(JToken.DeepEquals(originalConfig, JObject.FromObject(config)));
    }

    [Fact]
    public void PluginExposesDirectionOnlyAndHasNoServiceCommandProperties()
    {
        var properties = typeof(global::Spectrum.Configs.ShutterConfig).GetProperties().Select(p => p.Name).ToArray();
        Assert.Contains("ReverseShutter", properties);
        Assert.DoesNotContain("OpenCmd", properties);
        Assert.DoesNotContain("CloseCmd", properties);
        Assert.DoesNotContain("OpenForDark", properties);
    }
}
