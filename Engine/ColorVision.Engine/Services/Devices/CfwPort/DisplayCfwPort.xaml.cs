#pragma warning disable CA1816
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.UI;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.CfwPort
{
    /// <summary>
    /// DisplayCfwPort.xaml 的交互逻辑
    /// </summary>
    public partial class DisplayCfwPort : UserControl, IDisPlayControl, IDisposable
    {

        public DeviceCfwPort Device { get; set; }
        private MQTTCfwPort DService { get => Device.DService; }
        private DeviceCfwPort? subscribedDevice;
        private MQTTCfwPort? subscribedService;
        private bool disposed;
        private bool portCommandPending;
        private bool refreshingPortMappings;

        public string DisPlayName => Device.Config.Code;
        public string PersistenceKey => Device.Config.Code;

        public DisplayCfwPort(DeviceCfwPort device)
        {
            Device = device;
            InitializeComponent();
        }
        private void UserControl_Initialized(object sender, EventArgs e)
        {
            DataContext = Device;
            this.ApplyChangedSelectedColor(DisPlayBorder);
            RefreshPortMappings();
            subscribedDevice = Device;
            subscribedService = DService;
            subscribedDevice.ConfigChanged += Device_ConfigChanged;
            subscribedDevice.PropertyChanged += Device_PropertyChanged;
            subscribedDevice.DisplayConfig.PropertyChanged += DisplayConfig_PropertyChanged;

            DService_DeviceStatusChanged(sender, DService.DeviceStatus);
            subscribedService.DeviceStatusChanged += DService_DeviceStatusChanged;
        }

        private void Device_ConfigChanged(object? sender, EventArgs e) => RefreshPortMappings();

        private void DisplayConfig_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(DisplayCfwPortConfig.WheelCount) or nameof(DisplayCfwPortConfig.SecondWheelStart))) return;
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => DisplayConfig_PropertyChanged(sender, e)); return; }
            if (!disposed && ReferenceEquals(sender, Device.DisplayConfig)) RefreshPortMappings();
        }

        private void RefreshPortMappings()
        {
            refreshingPortMappings = true;
            try
            {
                var mapping = Device.FilterWheelConfig.HoleMapping;
                CombPort.ItemsSource = mapping;
                var display = Device.DisplayConfig;
                CombPort.SelectedValue = display.TargetPortNum ?? Device.ConfirmedPort;
                bool dual = display.UsesTwoWheels(Device.Config.Ports);
                SingleWheelPositions.Visibility = dual ? Visibility.Collapsed : Visibility.Visible;
                DualWheelPositions.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
                if (dual)
                {
                    var holes = mapping.Where(h => h.HoleIndex >= 0 && h.HoleIndex < Device.Config.Ports).ToArray();
                    FirstWheelTarget.ItemsSource = holes.Where(h => h.HoleIndex < display.SecondWheelStart).ToArray();
                    SecondWheelTarget.ItemsSource = holes.Where(h => h.HoleIndex >= display.SecondWheelStart).ToArray();
                    FirstWheelTarget.SelectedValue = display.FirstWheelTargetPortNum ?? display.TargetPortNum;
                    SecondWheelTarget.SelectedValue = display.SecondWheelTargetPortNum ?? display.TargetPortNum;
                }
            }
            finally { refreshingPortMappings = false; }
            RefreshRecentPositions();
            RefreshCurrentPosition();
        }

        private void TargetHole_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (refreshingPortMappings) return;
            if (sender is ComboBox { SelectedValue: int port })
            {
                if (sender == FirstWheelTarget) Device.DisplayConfig.FirstWheelTargetPortNum = port;
                else if (sender == SecondWheelTarget) Device.DisplayConfig.SecondWheelTargetPortNum = port;
                else Device.DisplayConfig.TargetPortNum = port;
            }
            RefreshPositionActions();
        }

        private void Device_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(DeviceCfwPort.ConfirmedPort) or nameof(DeviceCfwPort.RecentPositions))) return;
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Device_PropertyChanged(sender, e)); return; }
            if (disposed || !ReferenceEquals(sender, Device)) return;
            if (e.PropertyName == nameof(DeviceCfwPort.RecentPositions)) RefreshRecentPositions();
            else RefreshCurrentPosition();
        }

        private string HoleName(int? index) => index is int port
            ? CombPort.Items.OfType<HoleMap>().FirstOrDefault(hole => hole.HoleIndex == port)?.HoleName ?? port.ToString(CultureInfo.CurrentCulture)
            : "—";

        private void RefreshRecentPositions()
        {
            if (DualWheelPositions.Visibility != Visibility.Visible) return;
            var (first, second) = Device.RecentPositions;
            FirstWheelPosition.Text = HoleName(first);
            SecondWheelPosition.Text = HoleName(second);
            refreshingPortMappings = true;
            try
            {
                if (FirstWheelTarget.SelectedItem == null && first.HasValue) FirstWheelTarget.SelectedValue = first;
                if (SecondWheelTarget.SelectedItem == null && second.HasValue) SecondWheelTarget.SelectedValue = second;
            }
            finally { refreshingPortMappings = false; }
            RefreshPositionActions();
        }

        private void RefreshCurrentPosition()
        {
            CurrentHoleText.Text = HoleName(Device.ConfirmedPort);
            UnmappedPortText.Text = CurrentHoleText.Text;
            UnmappedPortText.Visibility = Device.ConfirmedPort is int raw && !CombPort.Items.OfType<HoleMap>().Any(h => h.HoleIndex == raw)
                ? Visibility.Visible : Visibility.Collapsed;
            if (CombPort.SelectedItem == null && Device.ConfirmedPort is int current)
            {
                refreshingPortMappings = true;
                try { CombPort.SelectedValue = current; }
                finally { refreshingPortMappings = false; }
            }
            RefreshPositionActions();
        }

        private void RefreshPositionActions()
        {
            var status = DService.DeviceStatus;
            PositionActions.IsEnabled = !portCommandPending && status != DeviceStatusType.Busy && DeviceCfwPort.HasOpenConnection(status);
            DiagnosticActions.Visibility = Device.CfwBackend.LocalOwned && DeviceCfwPort.HasOpenConnection(status)
                ? Visibility.Visible : Visibility.Collapsed;
            SwitchPositionButton.IsEnabled = CanSwitch(CombPort);
            FirstWheelSwitch.IsEnabled = CanSwitch(FirstWheelTarget);
            SecondWheelSwitch.IsEnabled = CanSwitch(SecondWheelTarget);
        }

        private bool CanSwitch(ComboBox target)
        {
            if (target.SelectedItem is not HoleMap hole) return false;
            if (Device.ConfirmedPort != hole.HoleIndex) return true;
            // Temporary spectrum moves may have updated one wheel after the last manual command.
            return (target == FirstWheelTarget && Device.RecentPositions.First != hole.HoleIndex)
                || (target == SecondWheelTarget && Device.RecentPositions.Second != hole.HoleIndex);
        }

        private void DService_DeviceStatusChanged(object? sender, DeviceStatusType e)
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => DService_DeviceStatusChanged(sender, e)); return; }
            if (disposed || !ReferenceEquals(Device, subscribedDevice) || !ReferenceEquals(DService, subscribedService)) return;
            OpeningPositionText.Visibility = e == DeviceStatusType.Opening && Device.CfwBackend.OpensLocally
                ? Visibility.Visible : Visibility.Collapsed;
            RefreshPositionActions();
            ButtonClose.IsEnabled = e != DeviceStatusType.Closing;
            void SetVisibility(UIElement element, Visibility visibility) { if (element.Visibility != visibility) element.Visibility = visibility; }
            void HideAllButtons()
            {
                SetVisibility(ButtonOpen, Visibility.Collapsed);
                SetVisibility(ButtonClose, Visibility.Collapsed);
                SetVisibility(ButtonInit, Visibility.Collapsed);
                SetVisibility(ButtonOffline, Visibility.Collapsed);
                SetVisibility(ButtonUnauthorized, Visibility.Collapsed);
                SetVisibility(TextBlockUnknow, Visibility.Collapsed);
                SetVisibility(PositionActions, Visibility.Collapsed);
            }
            HideAllButtons();

            switch (e)
            {
                case DeviceStatusType.Unauthorized:
                    SetVisibility(ButtonUnauthorized, Visibility.Visible);
                    break;
                case DeviceStatusType.Unknown:
                    SetVisibility(TextBlockUnknow, Visibility.Visible);
                    break;
                case DeviceStatusType.OffLine:
                    SetVisibility(ButtonOffline, Visibility.Visible);
                    break;
                case DeviceStatusType.UnInit:
                    SetVisibility(ButtonInit, Visibility.Visible);
                    break;
                case DeviceStatusType.Closing:
                    SetVisibility(ButtonClose, Visibility.Visible);
                    break;
                case DeviceStatusType.Closed:
                    SetVisibility(ButtonOpen, Visibility.Visible);
                    break;
                case DeviceStatusType.LiveOpened:
                case DeviceStatusType.Opening:
                case DeviceStatusType.Opened:
                case DeviceStatusType.Busy:
                case DeviceStatusType.Free:
                    SetVisibility(PositionActions, DeviceCfwPort.HasOpenConnection(e) ? Visibility.Visible : Visibility.Collapsed);
                    SetVisibility(ButtonClose, Visibility.Visible);
                    break;
                default:
                    break;
            }
        }

        public event RoutedEventHandler Selected;
        public event RoutedEventHandler Unselected;
        public event EventHandler SelectChanged;
        private bool _IsSelected;
        public bool IsSelected { get => _IsSelected; set { _IsSelected = value; SelectChanged?.Invoke(this, new RoutedEventArgs()); if (value) Selected?.Invoke(this, new RoutedEventArgs()); else Unselected?.Invoke(this, new RoutedEventArgs()); } }


        private void Open_Click(object sender, RoutedEventArgs e) => RunCommand(DService.Open);
        private void Close_Click(object sender, RoutedEventArgs e) => RunCommand(DService.Clsoe);

        private void SetPort_Click(object sender, RoutedEventArgs e)
        {
            var target = sender == FirstWheelSwitch ? FirstWheelTarget : sender == SecondWheelSwitch ? SecondWheelTarget : CombPort;
            if (target.IsVisible && CanSwitch(target) && target.SelectedItem is HoleMap hole) RunPortCommand(hole.HoleIndex);
        }

        private void CameraOffline_Click(object sender, RoutedEventArgs e) => RunCommand(DService.Open);

        private void GetPort_Click(object sender, RoutedEventArgs e) => RunPortCommand(null);

        private async void Diagnostic_Click(object sender, RoutedEventArgs e)
        {
            if (!PositionActions.IsEnabled || sender is not Button { Content: string command }) return;
            var wheel = Device;
            var ownsCommand = wheel.CapturePortCommandOwnership(wheel.DService);
            bool OwnsWheel() => !disposed && ReferenceEquals(wheel, Device) && ownsCommand();
            string title = $"{wheel.LocalConnection.PortName} · {command}";
            var owner = Application.Current.GetActiveWindow();
            if (command == "RESET" && MessageBox.Show(owner, EngineLocalization.Get("确定重新校准滤色轮到 0 位吗？"),
                title, MessageBoxButton.YesNo, MessageBoxImage.None, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (!OwnsWheel() || !PositionActions.IsEnabled) return;

            var notify = command == "RESET" ? CaptureSpectrumUpdate(OwnsWheel, false) : null;
            portCommandPending = true;
            RefreshPositionActions();
            try
            {
                var (reply, port) = await wheel.RunLocalDiagnosticAsync(command);
                if (!OwnsWheel()) return;
                if (port is int actual)
                {
                    notify?.Invoke(actual);
                    reply = actual == 0
                        ? EngineLocalization.Format($"滤色轮已重新校准到 0 位（{HoleName(actual)}）。")
                        : EngineLocalization.Format($"当前读到 {actual} 位（{HoleName(actual)}），请确认滤色轮是否已校准到 0 位。");
                }
                else
                {
                    reply = command == "VRS" ? EngineLocalization.Format($"固件版本回包：{reply}") : EngineLocalization.Format($"孔位数回包：{reply}");
                }
                MessageBox.Show(owner, reply, title, MessageBoxButton.OK,
                    port is > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
            catch (Exception error)
            {
                if (OwnsWheel()) MessageBox.Show(owner, error.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                portCommandPending = false;
                if (!disposed) RefreshPositionActions();
            }
        }

        private void RunPortCommand(int? requestedPort)
        {
            if (!PositionActions.IsEnabled) return;
            DeviceCfwPort wheel = Device;
            MQTTCfwPort service = wheel.DService;
            Func<bool> wheelOwnsCommand = wheel.CapturePortCommandOwnership(service);
            bool OwnsWheel() => !disposed && ReferenceEquals(wheel, Device) && wheelOwnsCommand();
            var notify = CaptureSpectrumUpdate(OwnsWheel, requestedPort.HasValue);
            portCommandPending = true;
            RefreshPositionActions();
            RunCommand(() => requestedPort is int port ? service.SetPort(port) : service.GetPort(), record =>
            {
                int actualPort = MQTTCfwPort.ReadPortReply(record, requestedPort)
                    ?? throw new InvalidOperationException("滤色轮未返回有效孔位。");
                notify(actualPort);
            }, OwnsWheel, () =>
            {
                portCommandPending = false;
                if (!disposed) RefreshPositionActions();
            });
        }

        private Action<int> CaptureSpectrumUpdate(Func<bool> ownsWheel, bool forceRestart)
        {
            ServiceManager? manager = ServiceManager.Current;
            string wheelCode = Device.Code;
            var recipients = manager?.DeviceServices.OfType<DeviceSpectrum>()
                .Where(spectrum => string.Equals(spectrum.Config.NDConfig.NDBindDeviceCode, wheelCode, StringComparison.Ordinal))
                .Select(spectrum => (Spectrum: spectrum, Target: spectrum.CaptureConfigurationTarget(), Binding: spectrum.Config.NDConfig,
                    Shared: spectrum.Config.NDConfig.IsBingNDDevice))
                .ToArray() ?? [];
            return actualPort =>
            {
                foreach (var (spectrum, target, binding, shared) in recipients)
                {
                    bool OwnsBinding() => ownsWheel() && ReferenceEquals(ServiceManager.Current, manager)
                        && manager!.DeviceServices.Any(device => ReferenceEquals(device, spectrum))
                        && ReferenceEquals(spectrum.Config.NDConfig, binding)
                        && binding.IsBingNDDevice == shared
                        && string.Equals(binding.NDBindDeviceCode, wheelCode, StringComparison.Ordinal)
                        && spectrum.IsConfigurationTargetCurrent(target);
                    if (!OwnsBinding()) continue;
                    spectrum.DisplayConfig.PortNum = actualPort;
                    if (OwnsBinding()) spectrum.ApplyCalibrationGroupForND(actualPort, forceRestart, target);
                }
            };
        }

        private void RunCommand(Func<MsgRecord> command, Action<MsgRecord>? success = null, Func<bool>? ownsReply = null,
            Action? finished = null)
        {
            DeviceCfwPort owner = Device;
            MQTTCfwPort service = owner.DService;
            bool OwnsReply() => !disposed && ReferenceEquals(Device, owner) && ReferenceEquals(owner.DService, service)
                && (ownsReply?.Invoke() ?? true);
            try
            {
                var record = command();
                int completed = 0;
                void Complete(object? sender, MsgRecordState state)
                {
                    if (state is not (MsgRecordState.Success or MsgRecordState.Fail or MsgRecordState.Timeout) || Interlocked.Exchange(ref completed, 1) != 0) return;
                    record.MsgRecordStateChanged -= Complete;
                    void Apply()
                    {
                        try
                        {
                            if (!OwnsReply()) return;
                            if (state == MsgRecordState.Success) success?.Invoke(record);
                            else MessageBox.Show(Application.Current.GetActiveWindow(), record.MsgReturn?.Message ?? "滤色轮命令超时。", "ColorVision");
                        }
                        catch (Exception ex) { MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, "ColorVision"); }
                        finally { finished?.Invoke(); }
                    }
                    if (Dispatcher.CheckAccess()) Apply();
                    else Dispatcher.BeginInvoke(Apply);
                }
                record.MsgRecordStateChanged += Complete;
                Complete(record, record.MsgRecordState);
            }
            catch (Exception ex)
            {
                finished?.Invoke();
                MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, "ColorVision");
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (subscribedDevice != null)
            {
                subscribedDevice.ConfigChanged -= Device_ConfigChanged;
                subscribedDevice.PropertyChanged -= Device_PropertyChanged;
                subscribedDevice.DisplayConfig.PropertyChanged -= DisplayConfig_PropertyChanged;
            }
            if (subscribedService != null) subscribedService.DeviceStatusChanged -= DService_DeviceStatusChanged;
        }
    }
}
