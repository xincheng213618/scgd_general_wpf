using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.SMU.Configs;
using ColorVision.Themes;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.Engine.Services.Devices.SMU
{
    public partial class EditSMU : Window
    {
        private readonly ConfigSMU target;
        private readonly DisplaySMUConfig displayTarget;
        private readonly Func<string?>? createDevice;
        private readonly (DeviceSMU Device, DeviceConfigurationTarget Target)? openingDevice;
        private CancellationTokenSource? search;
        internal DeviceConfigurationTarget? OpeningConfigurationTarget => openingDevice?.Target;
        public SmuConfigurationDraft Draft { get; }
        public ConfigSMU EditConfig => Draft.Config;
        public ICommand SelectDeviceCommand { get; }

        internal EditSMU(DeviceSMU device) : this(device.Config, device.DisplayConfig)
        {
            openingDevice = (device, device.CaptureConfigurationTarget());
        }

        public EditSMU(ConfigSMU config, DisplaySMUConfig displayConfig) : this(config, displayConfig, [], null) { }

        internal EditSMU(ConfigSMU config, DisplaySMUConfig displayConfig, IReadOnlyList<DeviceCreationLicenseChoice> licenses, Func<string?>? createDevice)
        {
            target = config;
            displayTarget = displayConfig;
            this.createDevice = createDevice;
            Draft = new SmuConfigurationDraft(config, displayConfig, creating: createDevice != null);
            SelectDeviceCommand = new RelayCommand<DiscoveredSmu>(SelectDevice, device => device != null &&
                (!Draft.IsNet || Draft.IpAddress != device.IpAddress || EditConfig.DevType != device.Driver));
            InitializeComponent();
            this.ApplyCaption();
            DataContext = this;
            AddFields(NameFields, EditConfig, nameof(ConfigSMU.Name));
            if (createDevice != null)
            {
                Title = EngineLocalization.Get("创建源表");
                OkButton.Content = Properties.Resources.CreateDevice;
                ConnectionHint.Text = EngineLocalization.Get("关闭自动连接时，可先创建设备，稍后再填写连接地址。");
                DeviceCreationFields.AddCameraLicensePicker(LicenseFields, EditConfig, licenses);
            }
            else AddFields(LicenseFields, EditConfig, nameof(ConfigSMU.SN));
            AddFields(DeviceTypeFields, EditConfig, nameof(ConfigSMU.DevType));
            AddFields(AutoConnectFields, EditConfig, nameof(ConfigSMU.IsAutoStart));
            AddFields(LocalFields, Draft.DisplayConfig, nameof(DisplaySMUConfig.UseLocalSmu), nameof(DisplaySMUConfig.LocalAutoConnect));
            AddFields(NetworkFields, EditConfig, nameof(ConfigSMU.IsNet));
            AddFields(SerialFields, Draft, nameof(SmuConfigurationDraft.SerialPortName));
            AddFields(BaudRateFields, Draft.DisplayConfig, nameof(DisplaySMUConfig.LocalBaudRate));
            AddFields(ServiceBaudRateFields, EditConfig, nameof(ConfigSMU.BaudRate));
            AddFields(MeasurementFields, EditConfig, nameof(ConfigSMU.Is4Wire), nameof(ConfigSMU.IsFront), nameof(ConfigSMU.DelayTime));
            AddFields(NplcFields, EditConfig, nameof(ConfigSMU.Nplc));
            AddFields(DisplayFields, Draft.DisplayConfig, nameof(DisplaySMUConfig.IsUseLimitSigned));
            Closed += (_, _) => search?.Cancel();
        }

        private static void AddFields(Panel panel, object config, params string[] names)
        {
            foreach (string name in names)
            {
                var field = PropertyEditorHelper.GenProperties(config, name, Properties.Resources.ResourceManager);
                field.Margin = new Thickness(0, 3, 0, 3);
                field.MinHeight = 28;
                if (panel.Name is "MeasurementFields" or "NplcFields" or "DisplayFields")
                    foreach (UIElement child in field.Children)
                        if (child is TextBox or ComboBox) ((Control)child).MinWidth = 100;
                panel.Children.Add(field);
            }
        }

        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            if (search != null || !Draft.DisplayConfig.UseLocalSmu) return;
            using var cancellation = new CancellationTokenSource();
            search = cancellation;
            SearchButton.IsEnabled = false;
            SearchResults.ItemsSource = null;
            SearchStatus.Text = EngineLocalization.Get("正在搜索局域网中的 Keithley 源表…");
            SearchStatus.Visibility = Visibility.Visible;
            try
            {
                var devices = await SmuDeviceDiscovery.DiscoverAsync(cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                SearchResults.ItemsSource = devices;
                if (devices.Count == 0)
                    SearchStatus.Text = EngineLocalization.Get("未找到源表。请检查电脑与仪器是否在同一网段、仪器是否启用 mDNS，也可手动填写 IP 地址。");
                else
                    SearchStatus.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log4net.LogManager.GetLogger(typeof(EditSMU)).Warn("SMU discovery failed", ex);
                if (!cancellation.IsCancellationRequested)
                    SearchStatus.Text = EngineLocalization.Format($"搜索源表失败：{ex.Message}");
            }
            finally
            {
                search = null;
                if (!cancellation.IsCancellationRequested) SearchButton.IsEnabled = true;
            }
        }

        private void SelectDevice(DiscoveredSmu? device)
        {
            if (device == null) return;
            SetIpEditing(false);
            Draft.IpAddress = device.IpAddress;
            Draft.IsNet = true;
            EditConfig.DevType = device.Driver;
            StatusText.Text = string.Empty;
            CommandManager.InvalidateRequerySuggested();
        }

        private void IpEdit_Click(object sender, RoutedEventArgs e)
        {
            SetIpEditing(IpAddressBox.IsReadOnly);
        }

        private void SetIpEditing(bool editing)
        {
            IpAddressBox.IsReadOnly = !editing;
            IpEditButton.Content = editing ? Properties.Resources.OK : Properties.Resources.Edit;
            if (editing)
            {
                IpAddressBox.FocusFirstSegment();
            }
        }

        private void IpAddress_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && !IpAddressBox.IsReadOnly)
            {
                SetIpEditing(false);
                e.Handled = true;
            }
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Keyboard.ClearFocus();
            if (createDevice != null)
            {
                if (!DeviceCreationFields.TryCommitSettings(Settings))
                {
                    StatusText.Text = EngineLocalization.Get("CreateDeviceInvalidSetting");
                    return;
                }
                if (string.IsNullOrWhiteSpace(EditConfig.Name))
                {
                    StatusText.Text = string.Format(CultureInfo.CurrentCulture, Properties.Resources.FieldCannotBeBlank, Properties.Resources.DeviceName);
                    NameFields.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                    return;
                }
                EditConfig.Name = EditConfig.Name.Trim();
            }
            if (openingDevice is { } opening && !opening.Device.TryAdmitConfigurationEdit(opening.Target, this)) return;
            bool valid = createDevice != null ? Draft.TryPrepareCreation(out string error) : Draft.TryApply(target, displayTarget, out error);
            if (!valid)
            {
                StatusText.Text = error;
                if (Draft.IsNet) SetIpEditing(true);
                return;
            }
            if (createDevice?.Invoke() is { } creationError)
            {
                StatusText.Text = creationError;
                return;
            }
            DialogResult = true;
        }
    }
}
