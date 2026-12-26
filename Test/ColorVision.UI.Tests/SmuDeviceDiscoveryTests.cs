using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Configs;
using ColorVision.Engine.Services.Types;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using ColorVision.UI.Authorizations;
using cvColorVision;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Zeroconf;

namespace ColorVision.UI.Tests;

public sealed class SmuDeviceDiscoveryTests
{
    [Fact]
    public void OnlyLiveKeithleySourceMetersWithUsableIpv4AddressesAreOfferedOnce()
    {
        var devices = SmuDeviceDiscovery.GetDevices([
            new Host("192.0.2.11", new Service("2450", "K11")),
            new Host("192.0.2.12", new Service("2604B", "", "_scpi-raw._tcp.local.")),
            new Host("192.0.2.12", new Service(" MODEL 2604b ", "K12")),
            new Host("192.0.2.13", new Service("2602A", "K13")),
            new Host("192.0.2.14", new Service("2604B", "other", manufacturer: "Other")),
            new Host("192.0.2.15", new Service("DMM6500", "meter")),
            new Host("192.0.2.16", new Service("2612B", "web", "_http._tcp.local.")),
            new Host("192.0.2.17", new Service("2636B", "offline", ttl: 0)),
            new Host("fe80::1", new Service("2602B", "IPv6")),
            new Host("0.0.0.0", new Service("2604B", "unassigned"))
        ]);
        Assert.Equal(3, devices.Count);
        Assert.Contains(new DiscoveredSmu("2450", "192.0.2.11", "K11", Pss_Type.Keithley_2400), devices);
        Assert.Contains(new DiscoveredSmu("2604B", "192.0.2.12", "K12", Pss_Type.Keithley_2600), devices);
        Assert.Contains(new DiscoveredSmu("2602A", "192.0.2.13", "K13", Pss_Type.Keithley_2600), devices);
    }

    [Fact]
    public Task SelectingAnInstrumentChangesOnlyTheDraftAndPreservesSerialSettingsAndLicense() => WpfTestHost.Invoke(async () =>
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var config = new ConfigSMU { Name = "SMU", DevType = Pss_Type.Keithley_2400, DevName = "COM7", SN = "license" };
        var display = new DisplaySMUConfig { UseLocalSmu = true, LocalBaudRate = SMUSerialBaudRate.Baud19200 };
        EditSMU? window = null;
        try
        {
            foreach (var dictionary in theme) resources.Add(dictionary);
            window = new EditSMU(config, display) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            window.Show();
            window.SearchResults.ItemsSource = SmuDeviceDiscovery.GetDevices([new Host("192.0.2.12", new Service("2604B", "K12"))]);
            window.UpdateLayout();
            var mode = ViewHelper.FindVisualChild<ToggleSwitch>(window.NetworkFields);
            Assert.False(mode.IsChecked);
            Assert.True(window.SerialSection.IsVisible);
            Assert.True(window.SearchButton.IsVisible);

            var choose = ViewHelper.FindVisualChild<Button>(window.SearchResults);
            choose.Command.Execute(choose.CommandParameter);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(choose.IsEnabled);
            Assert.True(mode.IsChecked);
            Assert.False(window.SerialSection.IsVisible);
            Assert.True(window.NetworkSection.IsVisible);
            Assert.Equal("192.0.2.12", window.IpAddressBox.Text);
            Assert.Equal(Pss_Type.Keithley_2600, window.EditConfig.DevType);
            Assert.False(config.IsNet);
            Assert.Equal("COM7", config.DevName);
            Assert.Equal(Pss_Type.Keithley_2400, config.DevType);

            mode.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            Assert.True(window.SerialSection.IsVisible);
            Assert.Equal("COM7", window.Draft.SerialPortName);
            mode.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert.True(window.Draft.TryApply(config, display, out var error), error);
            Assert.True(config.IsNet);
            Assert.Equal("192.0.2.12", config.DevName);
            Assert.Equal("license", config.SN);
            Assert.Equal(SMUSerialBaudRate.Baud19200, display.LocalBaudRate);
            window.Draft.DisplayConfig.UseLocalSmu = false;
            Assert.False(window.SearchButton.IsVisible);
            Assert.False(window.SearchResults.IsVisible);
        }
        finally
        {
            window?.Close();
            foreach (var dictionary in theme) resources.Remove(dictionary);
        }
    });

    [Fact]
    public void UnconfiguredCreationKeepsTheGeneratedAddressAndRequiresAutoConnectOff()
    {
        Assert.True(DeviceServiceFactoryRegistry.TryGetFactory(ServiceTypes.SMU, out var factory));
        var creation = new DeviceCreationDraft(factory!);
        var config = Assert.IsType<ConfigSMU>(creation.Config);
        var draft = new SmuConfigurationDraft(config, creation.SmuDisplay!, creating: true);
        draft.DisplayConfig.LocalAutoConnect = true;
        Assert.False(draft.TryPrepareCreation(out _));
        draft.DisplayConfig.LocalAutoConnect = false;
        draft.SerialPortName = "invalid";
        Assert.False(draft.TryPrepareCreation(out _));
        draft.SerialPortName = string.Empty;
        Assert.True(draft.TryPrepareCreation(out var error), error);
        Assert.False(creation.CaptureChanges().HasValues);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WizardCommitsLocalNetworkOrServiceSerialSettingsOnlyOnCreate(bool local) => WpfTestHost.Invoke(async () =>
    {
        var previousDao = SysResourceDao.Instance;
        var previousConfig = ConfigService.Instance;
        var previousAuth = Authorization.Instance;
        var manager = new ServiceManager(Dispatcher.CurrentDispatcher);
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            foreach (var dictionary in theme) resources.Add(dictionary);
            var handler = new ConfigHandler { IsAutoSave = false };
            TestEnvironment.SetConfig(handler);
            Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
            var dao = SysResourceDao.Instance = new SysResourceDao(new LocalTemplateStore(Path.ChangeExtension(handler.ConfigFilePath, ".db")), () => false);
            var snapshot = new ServiceManager.ServiceHierarchySnapshot([new() { Id = 42, Value = (int)ServiceTypes.SMU }],
                new([], [], [], []), 0, LocalResourceDao: dao);
            Assert.True(await manager.ReloadServicesAsync(() => snapshot, () => true, () => { }));
            var wizard = new CreateDeviceWindow(manager) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            var drive = ExerciseWizard();
            bool? created = wizard.ShowDialog();
            await drive;
            Assert.True(created);
            var device = Assert.IsType<DeviceSMU>(wizard.CreatedDevice);
            Assert.Same(device, Assert.Single(manager.DeviceServices));
            Assert.Equal("SMU", device.Name);
            Assert.Equal(local, device.DisplayConfig.UseLocalSmu);
            Assert.Equal(local ? "192.0.2.12" : "COM7", device.Config.DevName);
            Assert.Equal(local, device.Config.IsNet);
            Assert.Equal(local ? SMUSerialBaudRate.Baud9600 : SMUSerialBaudRate.Baud57600, device.Config.BaudRate);
            Assert.Equal(Pss_Type.Keithley_2600, device.Config.DevType);
            Assert.Equal(0.01, device.Config.Nplc);
            Assert.Equal(SMUSerialBaudRate.Baud19200, device.DisplayConfig.LocalBaudRate);
            Assert.False(device.DisplayConfig.LocalAutoConnect);
            Assert.DoesNotContain("LocalBaudRate", device.SysResourceModel.Value);

            async Task ExerciseWizard()
            {
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                try
                {
                    Assert.True(wizard.NextButton.IsEnabled, wizard.StatusText.Text);
                    foreach (bool save in new[] { false, true })
                    {
                        var edit = wizard.Dispatcher.InvokeAsync(() =>
                        {
                            var editor = Assert.Single(wizard.OwnedWindows.OfType<EditSMU>());
                            try
                            {
                                Assert.Equal("SMU", editor.EditConfig.Name);
                                Assert.Equal(ColorVision.Engine.Properties.Resources.CreateDevice, editor.OkButton.Content);
                                Assert.Empty(editor.SearchResults.Items);
                                Assert.False(editor.Draft.IsNet);
                                editor.Draft.DisplayConfig.LocalBaudRate = SMUSerialBaudRate.Baud19200;
                                if (local)
                                {
                                    editor.SearchResults.ItemsSource = SmuDeviceDiscovery.GetDevices([new Host("192.0.2.12", new Service("2604B", "K12"))]);
                                    editor.UpdateLayout();
                                    var choose = ViewHelper.FindVisualChild<Button>(editor.SearchResults);
                                    choose.Command.Execute(choose.CommandParameter);
                                }
                                else
                                {
                                    editor.EditConfig.DevType = Pss_Type.Keithley_2600;
                                    editor.Draft.SerialPortName = "COM7";
                                    var localRate = ViewHelper.FindVisualChild<ComboBox>(editor.BaudRateFields);
                                    Assert.True(localRate.IsVisible);
                                    editor.Draft.DisplayConfig.UseLocalSmu = false;
                                    editor.UpdateLayout();
                                    var serviceRate = ViewHelper.FindVisualChild<ComboBox>(editor.ServiceBaudRateFields);
                                    Assert.False(localRate.IsVisible);
                                    Assert.True(serviceRate.IsVisible);
                                    Assert.Equal(SMUSerialBaudRate.Baud9600, serviceRate.SelectedValue);
                                    serviceRate.SetCurrentValue(Selector.SelectedValueProperty, SMUSerialBaudRate.Baud57600);
                                    editor.Draft.IsNet = true;
                                    Assert.False(serviceRate.IsVisible);
                                    editor.Draft.IsNet = false;
                                    Assert.Equal(SMUSerialBaudRate.Baud57600, serviceRate.SelectedValue);
                                }
                                if (save)
                                {
                                    Assert.Equal(1, editor.EditConfig.Nplc);
                                    editor.EditConfig.Nplc = 0.01;
                                    editor.OkButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                                    Assert.True(editor.DialogResult, editor.StatusText.Text);
                                }
                            }
                            finally { if (editor.IsVisible) editor.Close(); }
                        }, DispatcherPriority.Loaded);
                        wizard.NextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        await edit;
                        if (!save)
                        {
                            Assert.Empty(dao.GetLocal());
                            Assert.Empty(manager.DeviceServices);
                            Assert.False(DisplayConfigManager.Instance.Configs.ContainsKey("DEV.SMU.Default"));
                        }
                    }
                }
                finally { if (wizard.IsVisible) wizard.Close(); }
            }
        }
        finally
        {
            foreach (var device in manager.DeviceServices) device.Dispose();
            foreach (var dictionary in theme) resources.Remove(dictionary);
            SysResourceDao.Instance = previousDao;
            TestEnvironment.SetConfig(previousConfig);
            Authorization.Instance = previousAuth;
        }
    });

    private sealed class Host(string address, IService service) : IZeroconfHost
    {
        public string DisplayName => service.ServiceName;
        public string Id => address;
        public string IPAddress => address;
        public IReadOnlyList<string> IPAddresses => [address];
        public IReadOnlyDictionary<string, IService> Services { get; } = new Dictionary<string, IService> { [service.ServiceName] = service };
    }

    private sealed class Service(string model, string serial, string name = "_lxi._tcp.local.", string manufacturer = "Keithley Instruments Inc.", int ttl = 120) : IService
    {
        public string Name => name;
        public string ServiceName => $"SMU.{name}";
        public int Port => 80;
        public int Ttl => ttl;
        public IReadOnlyList<IReadOnlyDictionary<string, string>> Properties { get; } =
            [new Dictionary<string, string> { ["manufacturer"] = manufacturer, ["Model"] = model, ["SerialNumber"] = serial }];
    }
}
