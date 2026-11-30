using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhySpectrums;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Terminal;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Newtonsoft.Json;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services
{
    public class ExportWindowService : MenuItemBase
    {
        public override string OwnerGuid => MenuItemConstants.Tool;
        public override string Header => Properties.Resources.WindowServiceTitle;
        public override int Order => 1;

        public override void Execute()
        {
            new WindowService() { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }
    }
    /// <summary>
    /// WindowService.xaml 的交互逻辑
    /// </summary>
    public partial class WindowService : Window
    {
        private string? _copilotContextSourceId;
        private List<(ServiceObjectBase Service, string Configuration)>? _initialConfiguration;

        public WindowService()
        {
            InitializeComponent();
            this.ApplyCaption();
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            var services = ServiceManager.GetInstance();
            DevicesList.ItemsSource = services.DeviceServices;
            _initialConfiguration = CaptureConfiguration(services.TypeServices);
            ConfigurationSourceSelector.SelectedValue = WorkstationConfigurationSettings.Instance.Source;
            ConfigurationSourceSelector.IsEnabled = AccessControl.Evaluate("device.configure", PermissionMode.Administrator).Allowed;
            ConfigurationSourceSelector.SelectionChanged += ConfigurationSourceChanged;
            string active = WorkstationConfiguration.ActiveSource == WorkstationConfigurationSource.Local
                ? EngineLocalization.Get("WorkstationSourceLocal") : "MySQL";
            ActiveConfigurationSource.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                EngineLocalization.Get("WorkstationSourceActive"), active);
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (DevicesList.SelectedIndex == -1 && DevicesList.HasItems)
                DevicesList.SelectedIndex = 0;
        }

        private void ConfigurationSourceChanged(object sender, SelectionChangedEventArgs e)
        {
            var settings = WorkstationConfigurationSettings.Instance;
            if (ConfigurationSourceSelector.SelectedValue is not WorkstationConfigurationSource source || settings.Source == source) return;

            string error;
            if (!AccessControl.Evaluate("device.configure", PermissionMode.Administrator).Allowed)
                error = EngineLocalization.Get("当前权限不足，无法保存设备配置。");
            else if (ConfigHandler.GetInstance().TrySaveAndPublish(new WorkstationConfigurationSettings { Source = source },
                () => settings.Source = source, out error) == ConfigSavePublicationStatus.PersistedAndPublished)
                return;

            ConfigurationSourceSelector.SelectedValue = settings.Source;
            MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void DevicesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var device = DevicesList.SelectedItem as DeviceService;
            StackPanelShow.Children.Clear();
            DetailHeader.DataContext = device;
            DetailHeader.Visibility = device == null ? Visibility.Collapsed : Visibility.Visible;
            DetailSubtitle.Text = device?.Code ?? string.Empty;
            DetailSubtitle.Visibility = string.IsNullOrEmpty(DetailSubtitle.Text) ? Visibility.Collapsed : Visibility.Visible;
            if (device != null)
            {
                StackPanelShow.Children.Add(device.GetDeviceInfo());
                PublishCopilotDeviceContext(device);
            }
            else
            {
                ClearCopilotDeviceContext();
            }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (DevicesList.SelectedItem is DeviceService device)
                PublishCopilotDeviceContext(device);
            else
                ClearCopilotDeviceContext();
        }

        private void ConfigureDataPath_Click(object sender, RoutedEventArgs e)
        {
            var services = ServiceManager.GetInstance();
            bool pathOnlyChange = _initialConfiguration?.SequenceEqual(CaptureConfiguration(services.TypeServices)) == true;
            var dialog = new DeviceDataPathWindow(new DeviceDataPathConfiguration(ConfigHandler.GetInstance(), () => ServiceManager.GetInstance().DeviceServices))
            {
                Owner = this,
            };
            dialog.ShowDialog();
            if (dialog.HasApplied && pathOnlyChange) _initialConfiguration = CaptureConfiguration(services.TypeServices);
        }

        protected override void OnClosed(EventArgs e)
        {
            ClearCopilotDeviceContext();
            ServiceManager.GetInstance().PublishCurrentCopilotDisplayContext();
            base.OnClosed(e);
        }

        private void PublishCopilotDeviceContext(DeviceService device)
        {
            try
            {
                var bundle = device.CaptureCopilotContext();
                CopilotBusinessContextCoordinator.Publish(bundle);
                _copilotContextSourceId = bundle.SourceId;
            }
            catch
            {
                ClearCopilotDeviceContext();
            }
        }

        private void ClearCopilotDeviceContext()
        {
            var sourceId = _copilotContextSourceId;
            _copilotContextSourceId = null;
            if (!string.IsNullOrWhiteSpace(sourceId))
                CopilotLiveContextRegistry.Clear(sourceId);
        }

        // Compare only configuration and resource identity, never heartbeat/selection/runtime status.
        internal static List<(ServiceObjectBase Service, string Configuration)> CaptureConfiguration(IEnumerable<Types.TypeService> types)
        {
            var result = new List<(ServiceObjectBase, string)>();
            foreach (var type in types)
            {
                result.Add((type, type.Name));
                foreach (var terminal in type.VisualChildren.OfType<TerminalService>())
                {
                    result.Add((terminal, JsonConvert.SerializeObject(terminal.Config)));
                    foreach (var device in terminal.VisualChildren.OfType<DeviceService>())
                        result.Add((device, JsonConvert.SerializeObject(device.GetConfig())));
                }
            }
            return result;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel || _initialConfiguration == null) return;
            try
            {
                var current = CaptureConfiguration(ServiceManager.GetInstance().TypeServices);
                if (!_initialConfiguration.SequenceEqual(current))
                    ServiceManager.GetInstance().GenDeviceDisplayControl();
                _initialConfiguration = current;
            }
            catch (Exception exception)
            {
                e.Cancel = true;
                MessageBox.Show(this, exception.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ButtonPhyCameraManager_Click(object sender, RoutedEventArgs e)
        {
            new PhyCameraManagerWindow() { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }

        private void ButtonCreateDevice_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new CreateDeviceWindow(ServiceManager.GetInstance()) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.CreatedDevice is not { } device || !DevicesList.Items.Contains(device)) return;

            DevicesList.SelectedItem = device;
            DevicesList.ScrollIntoView(device);
        }

        private void ButtonPhySpectrumManager_Click(object sender, RoutedEventArgs e)
        {
            var device = DevicesList.SelectedItem as DeviceSpectrum;
            int port = device != null && int.TryParse(device.Config.ComPort, out int parsed) ? parsed : 0;
            new PhySpectrumManagerWindow(device?.Config.SN, port) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }

    }
}
