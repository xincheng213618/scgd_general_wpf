using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Terminal;
using ColorVision.Themes;
using ColorVision.UI;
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
        private List<(ServiceObjectBase Service, string Configuration)>? _initialConfiguration;

        public WindowService()
        {
            InitializeComponent();
            PropertyEditorHelper.ConfigureCommandCards(DeviceContent, (Style)DeviceContent.FindResource("DeviceActionCard"),
                nameof(ServiceObjectBase.DeleteCommand), nameof(DeviceSpectrum.OpenPhysicalSpectrumManagerCommand),
                nameof(DeviceSpectrum.ApplyCalibrationGroupCommand), nameof(DeviceSpectrum.GetSpectrSerialNumberCommand),
                nameof(DeviceSpectrum.SelfAdaptionInitDarkCommand), nameof(DeviceSpectrum.SelfAdaptionInitDarkSettingCommand),
                nameof(DeviceSpectrum.EmissionSP100SettingCommand));
            this.ApplyCaption();
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            var services = ServiceManager.GetInstance();
            DevicesList.ItemsSource = services.DeviceServices;
            _initialConfiguration = CaptureConfiguration(services.TypeServices);
            string active = WorkstationConfiguration.UseLocal
                ? EngineLocalization.Get("WorkstationSourceLocal") : "MySQL";
            ActiveConfigurationSource.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                EngineLocalization.Get("WorkstationSourceActive"), active);
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (DevicesList.SelectedIndex == -1 && DevicesList.HasItems)
                DevicesList.SelectedIndex = 0;
        }

        private void DevicesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var device = DevicesList.SelectedItem as DeviceService;
            DetailHeader.DataContext = device;
            DetailHeader.Visibility = device == null ? Visibility.Collapsed : Visibility.Visible;
            DetailSubtitle.Text = device?.Code ?? string.Empty;
            DetailSubtitle.Visibility = string.IsNullOrEmpty(DetailSubtitle.Text) ? Visibility.Collapsed : Visibility.Visible;
            DeviceContent.Content = device?.GetDeviceInfo();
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

    }
}
