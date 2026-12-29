using ColorVision.Engine.Messages; // Added
using ColorVision.Engine.Services.Devices.SMU.Configs;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Views;
using ColorVision.Engine.Templates;
using ColorVision.UI;
using log4net;
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;


namespace ColorVision.Engine.Services.Devices.SMU
{
    /// <summary>
    /// DisplaySMU.xaml 的交互逻辑
    /// </summary>
    public partial class DisplaySMU : UserControl, IDisPlayControl
    {

        private static readonly ILog log = LogManager.GetLogger(typeof(DisplaySMU));

        public DeviceSMU Device { get; set; }
        private MQTTSMU DService { get => Device.DService;  }
        private ConfigSMU Config { get => Device.Config; }

        public ViewSMU View { get => Device.View; }

        public string DisPlayName => Device.Config.Name;
        public string PersistenceKey => Device.Config.Code;

        public DisplaySMU(DeviceSMU deviceSMU)
        {
            Device = deviceSMU;
            InitializeComponent();
        }

        private void UserControl_Initialized(object sender, EventArgs e)
        {
            DataContext = Device;
            EnsureTimedButtonOperations();
            DService_DeviceStatusChanged(sender,DService.DeviceStatus);

            ComboxVITemplate.ItemsSource = TemplateSMUParam.Params;
            ComboxVITemplate.SelectedIndex = 0;

            CbChannel.ItemsSource = Enum.GetValues<SMUChannelType>();
            this.AddViewConfig(Device.ViewRegistration, DisPlayName);
            this.ApplyChangedSelectedColor(DisPlayBorder);
        }

        private static bool IsReady(DeviceStatusType status) =>
            status is DeviceStatusType.Opened or DeviceStatusType.LiveOpened or DeviceStatusType.Free;

        private bool CanClose => Device.SmuBackend.LocalOwned || IsReady(DService.DeviceStatus);

        private string? ConnectionProgress => DService.DeviceStatus switch
        {
            DeviceStatusType.Opening => Properties.Resources.DeviceStatusOpening,
            DeviceStatusType.Closing => Properties.Resources.DeviceStatusClosing,
            DeviceStatusType.Busy when !Device.SmuBackend.LocalOwned => Properties.Resources.DeviceStatusBusy,
            _ => null
        };

        private void DService_DeviceStatusChanged(object? sender, DeviceStatusType status)
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => DService_DeviceStatusChanged(sender, status)); return; }

            bool ready = IsReady(status);
            bool showConnection = status != DeviceStatusType.OffLine && (status != DeviceStatusType.Unknown || Device.SmuBackend.LocalOwned);
            TextBlockUnknow.Visibility = status == DeviceStatusType.Unknown ? Visibility.Visible : Visibility.Collapsed;
            TextBlockOffLine.Visibility = status == DeviceStatusType.OffLine ? Visibility.Visible : Visibility.Collapsed;
            StackPanelContent.Visibility = showConnection ? Visibility.Visible : Visibility.Collapsed;
            StackPanelOpen.Visibility = ready || status == DeviceStatusType.Busy ? Visibility.Visible : Visibility.Collapsed;
            StackPanelOpen.IsEnabled = ready;
            ButtonSourceMeter1.IsEnabled = status is not (DeviceStatusType.Opening or DeviceStatusType.Closing)
                && (status != DeviceStatusType.Busy || Device.SmuBackend.LocalOwned);
            this.TryGetTimedButtonOperations()?.RefreshIdleState(ButtonSourceMeter1);
        }

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            DService.DeviceStatusChanged -= DService_DeviceStatusChanged;
            DService.DeviceStatusChanged += DService_DeviceStatusChanged;
            DService_DeviceStatusChanged(sender, DService.DeviceStatus);
        }
        private void UserControl_Unloaded(object sender, RoutedEventArgs e) => DService.DeviceStatusChanged -= DService_DeviceStatusChanged;

        public event RoutedEventHandler Selected;
        public event RoutedEventHandler Unselected;
        public event EventHandler SelectChanged;
        private bool _IsSelected;
        public bool IsSelected { get => _IsSelected; set { _IsSelected = value; SelectChanged?.Invoke(this, new RoutedEventArgs()); if (value) Selected?.Invoke(this, new RoutedEventArgs()); else Unselected?.Invoke(this, new RoutedEventArgs()); } }

        private void ButtonSourceMeter1_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                EnsureTimedButtonOperations();
                if (!CanClose)
                {
                    if (ServicesHelper.ShowLicenseFailureIfUnauthorized(this, Device)) return;
                    if (!cvColorVision.PassSx.IsSupportedDeviceType(Config.DevType)) return;
                    MsgRecord msgRecord = DService.Open(Config.IsNet, Config.DevName);
                    ServicesHelper.SendTimedCommand(this, button, msgRecord, onTerminalStateChanged: (record, state) =>
                    {
                        if (state == MsgRecordState.Fail)
                        {
                            MessageBox.Show(Application.Current.GetActiveWindow(), $"Fail,{record.MsgReturn.Message}", "ColorVision");
                        }
                    });

                }
                else
                {

                    MsgRecord msgRecord = DService.Close();
                    ServicesHelper.SendTimedCommand(this, button, msgRecord, onTerminalStateChanged: (record, state) =>
                    {
                        if (state == MsgRecordState.Fail)
                        {
                            MessageBox.Show(Application.Current.GetActiveWindow(), $"Fail,{record.MsgReturn.Message}", "ColorVision");
                        }
                    });
                }
            }
        }

        private void MeasureData_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                EnsureTimedButtonOperations();
                SMUSourceDisplayConfig sourceConfig = Device.DisplayConfig.CurrentSourceConfig;
                MsgRecord msgRecord = DService.GetData(Device.DisplayConfig.IsSourceV, sourceConfig.MeasureVal, sourceConfig.LmtVal, Device.DisplayConfig.Channel);
                if(msgRecord != null)
                {
                    ServicesHelper.SendTimedCommand(this, button, msgRecord, onTerminalStateChanged: (record, state) =>
                    {
                        if (state == MsgRecordState.Fail)
                        {
                            MessageBox.Show(Application.Current.GetActiveWindow(), $"Fail,{record.MsgReturn.Message}", "ColorVision");
                        }
                    });
                }
            }

        }
        private void StepMeasureData_Click(object sender, RoutedEventArgs e)
        {
            SMUSourceDisplayConfig sourceConfig = Device.DisplayConfig.CurrentSourceConfig;
            MsgRecord? msgRecord = DService.StepData(Device.DisplayConfig.IsSourceV, sourceConfig.MeasureVal, sourceConfig.LmtVal, Device.DisplayConfig.Channel);
            if (msgRecord != null && sender is Button button)
            {
                ServicesHelper.SendTimedCommand(this, button, msgRecord, onTerminalStateChanged: (record, state) =>
                {
                    if (state == MsgRecordState.Fail)
                    {
                        MessageBox.Show(Application.Current.GetActiveWindow(), $"Fail,{record.MsgReturn.Message}", "ColorVision");
                    }
                });
            }

        }
        private void MeasureDataClose_Click(object sender, RoutedEventArgs e)
        {
            DeviceSMU owner = Device;
            bool local = owner.SmuBackend.OpensLocally;
            var display = owner.DisplayConfig;
            SMUChannelType channel = display.Channel;
            MsgRecord record = owner.DService.CloseOutput(channel);
            if (sender is Button button) ServicesHelper.SendTimedCommand(this, button, record, onTerminalStateChanged: (reply, state) =>
            {
                if (state == MsgRecordState.Fail) MessageBox.Show(Application.Current.GetActiveWindow(), reply.MsgReturn.Message, "ColorVision");
            });
            if (!local)
            {
                owner.SmuBackend.MarkReadoutReset(channel);
                display.V = null;
                display.I = null;
            }
        }
        private async void VIScan_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || ComboxVITemplate.SelectedItem is not TemplateModel<SMUParam> templateModel) return;

            DeviceSMU device = Device;
            MQTTSMU service = device.DService;
            SMUChannelType channel = device.DisplayConfig.Channel;
            EnsureTimedButtonOperations();
            try
            {
                var (scan, completion) = service.ScanFromPanel(templateModel.Value, channel, static () => Task.Delay(1000));
                if (scan == null) return;

                ServicesHelper.SendTimedCommand(this, button, scan, onTerminalStateChanged: completion == null ? ReportLocalFailure : null);
                if (completion != null) await completion;
            }
            catch (Exception ex)
            {
                log.Warn($"源表 {device.Code} 通道 {channel} 扫描或关闭输出未完成。", ex);
                ShowError(ex.Message);
            }

            void ReportLocalFailure(MsgRecord record, MsgRecordState state)
            {
                if (state is not (MsgRecordState.Fail or MsgRecordState.Timeout)) return;
                string message = $"源表 {device.Code} 通道 {channel} 扫描失败，输出状态待确认。{record.MsgReturn?.Message}";
                log.Warn(message);
                ShowError(message);
            }

            void ShowError(string message)
            {
                if (ReferenceEquals(Device, device) && ReferenceEquals(device.DService, service) && !device.IsDisposed)
                    MessageBox.Show(Application.Current.GetActiveWindow(), message, "ColorVision");
            }

        }

        private TimedButtonOperationRegistry EnsureTimedButtonOperations()
        {
            TimedButtonOperationRegistry operations = this.GetTimedButtonOperations(BuildButtonOperationKey);
            operations.Register(ButtonSourceMeter1, options =>
            {
                options.ContentFactory = stats => ConnectionProgress ?? (CanClose
                    ? Properties.Resources.Close
                    : TimedButtonOperationTextFormatter.BuildCompactContent(Properties.Resources.Open, stats));
                options.ToolTipFactory = stats => ConnectionProgress ?? (CanClose
                    ? Properties.Resources.CloseSourceMeter
                    : TimedButtonOperationTextFormatter.BuildTooltip(Properties.Resources.OpenSourceMeter, stats));
            });

            operations.Register(MeasureDataButton);
            operations.Register(StepMeasureDataButton);
            operations.Register(CloseOutputButton);

            operations.Register(VIScanButton);

            return operations;
        }

        private string BuildButtonOperationKey(string actionKey)
        {
            return $"smu:{Device.Config.Code}:{actionKey}";
        }


        private void MenuItem_Template(object sender, RoutedEventArgs e)
        {
            if (sender is Control control)
            {
                TemplateEditorWindow windowTemplate;
                switch (control.Tag?.ToString() ?? string.Empty)
                {

                    case "SMUParam":
                        windowTemplate = new TemplateEditorWindow(new TemplateSMUParam());
                        windowTemplate.Owner = Window.GetWindow(this);
                        windowTemplate.ShowDialog();
                        break;
                }
            }
        }
    }
}
