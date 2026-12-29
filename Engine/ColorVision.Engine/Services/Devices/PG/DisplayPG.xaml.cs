#pragma warning disable CA1816
using ColorVision.Engine.Messages;
using ColorVision.Themes.Controls;
using ColorVision.UI;
using System;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.PG
{
    /// <summary>
    /// DisplayPG.xaml 的交互逻辑
    /// </summary>
    public partial class DisplayPG : UserControl, IDisPlayControl, IDisposable
    {
        private MQTTPG PGService { get => Device.DService; }
        private DevicePG Device { get; set; }
        public string DisPlayName => Device.Config.Name;
        public string PersistenceKey => Device.Config.Code;


        public DisplayPG(DevicePG devicePG)
        {
            Device = devicePG;
            InitializeComponent();
            DataContext = Device;
        }
        private void UserControl_Initialized(object sender, EventArgs e)
        {
            EnsureTimedButtonOperations();
            PGService_DeviceStatusChanged(sender, PGService.DeviceStatus);
            PGService.DeviceStatusChanged += PGService_DeviceStatusChanged;
            this.ApplyChangedSelectedColor(DisPlayBorder);
        }

        private void PGService_DeviceStatusChanged(object? sender, DeviceStatusType status)
        {
            TextBlockUnknow.Visibility = status == DeviceStatusType.Unknown ? Visibility.Visible : Visibility.Collapsed;
            TextBlockOffLine.Visibility = status == DeviceStatusType.OffLine ? Visibility.Visible : Visibility.Collapsed;
            StackPanelContent.Visibility = status is DeviceStatusType.Unknown or DeviceStatusType.OffLine
                ? Visibility.Collapsed : Visibility.Visible;
            bool connected = status is DeviceStatusType.Opened or DeviceStatusType.LiveOpened or DeviceStatusType.Busy or DeviceStatusType.Free;
            bool showClose = connected || status == DeviceStatusType.Opening;
            OpenButton.Visibility = showClose ? Visibility.Collapsed : Visibility.Visible;
            CloseButton.Visibility = showClose ? Visibility.Visible : Visibility.Collapsed;
            CommandPanel.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            var operations = this.TryGetTimedButtonOperations();
            operations?.RefreshIdleState(OpenButton);
            operations?.RefreshIdleState(CloseButton);
        }

        public event RoutedEventHandler Selected;
        public event RoutedEventHandler Unselected;
        public event EventHandler SelectChanged;
        private bool _IsSelected;
        public bool IsSelected { get => _IsSelected; set { _IsSelected = value; SelectChanged?.Invoke(this, new RoutedEventArgs()); if (value) Selected?.Invoke(this, new RoutedEventArgs()); else Unselected?.Invoke(this, new RoutedEventArgs()); } }


        private void PGOpen(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || ServicesHelper.ShowLicenseFailureIfUnauthorized(this, Device)) return;

            EnsureTimedButtonOperations();
            MsgRecord msgRecord = OpenPGFromConfig();
            SendTimedPGCommand(button, msgRecord, Properties.Resources.Open);
        }

        private void PGClose(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button) return;

            EnsureTimedButtonOperations();
            MsgRecord msgRecord = PGService.Close();
            SendTimedPGCommand(button, msgRecord, Properties.Resources.Close);
        }

        private MsgRecord OpenPGFromConfig()
        {
            CommunicateType communicateType = PGService.Config.IsNet ? CommunicateType.Tcp : CommunicateType.Serial;
            return PGService.Open(communicateType, PGService.Config.Addr, PGService.Config.Port);
        }

        private void SendTimedPGCommand(Button button, MsgRecord msgRecord, string operationName)
        {
            TimedButtonOperationRegistry operations = EnsureTimedButtonOperations();
            TimedButtonOperationScope? operationScope = operations.Begin(button, runningText: operationName);

            void OnMsgRecordStateChanged(object? s, MsgRecordState state)
            {
                if (!IsTerminalMsgRecordState(state))
                {
                    return;
                }

                msgRecord.MsgRecordStateChanged -= OnMsgRecordStateChanged;
                operationScope?.Complete(state == MsgRecordState.Success);
                operationScope = null;
                operations.RefreshIdleState(button);

                if (state != MsgRecordState.Success)
                {
                    MessageBox1.Show(
                        Application.Current.GetActiveWindow(),
                        BuildOperationFailureMessage(msgRecord, state, operationName),
                        "ColorVision");
                }
            }

            msgRecord.MsgRecordStateChanged += OnMsgRecordStateChanged;
            OnMsgRecordStateChanged(msgRecord, msgRecord.MsgRecordState);
        }

        private TimedButtonOperationRegistry EnsureTimedButtonOperations()
        {
            TimedButtonOperationRegistry operations = this.GetTimedButtonOperations(BuildButtonOperationKey);
            operations.Register(OpenButton, "open", options =>
            {
                options.ContentFactory = stats => TimedButtonOperationTextFormatter.BuildCompactContent(Properties.Resources.Open, stats);
                options.ToolTipFactory = stats => TimedButtonOperationTextFormatter.BuildTooltip(Properties.Resources.Open, stats);
            });
            operations.Register(CloseButton, "close", options =>
            {
                options.ContentFactory = stats => TimedButtonOperationTextFormatter.BuildCompactContent(Properties.Resources.Close, stats);
                options.ToolTipFactory = stats => TimedButtonOperationTextFormatter.BuildTooltip(Properties.Resources.Close, stats);
            });

            return operations;
        }

        private string BuildButtonOperationKey(string actionKey)
        {
            return $"pg:{Device.Config.Code}:{actionKey}";
        }

        private static bool IsTerminalMsgRecordState(MsgRecordState state)
        {
            return state == MsgRecordState.Success || state == MsgRecordState.Fail || state == MsgRecordState.Timeout;
        }

        private static string BuildOperationFailureMessage(MsgRecord msgRecord, MsgRecordState state, string operationName)
        {
            string status = state == MsgRecordState.Timeout ? Properties.Resources.Timeout : Properties.Resources.Failure;
            string message = msgRecord.MsgReturn?.Message;
            string operationFailure = $"{operationName} {status}";

            return string.IsNullOrWhiteSpace(message) ? operationFailure : $"{operationFailure}: {message}";
        }

        private void PGStartPG(object sender, RoutedEventArgs e) => PGService.PGStartPG();

        private void PGStopPG(object sender, RoutedEventArgs e) => PGService.PGStopPG();

        private void PGReSetPG(object sender, RoutedEventArgs e) => PGService.PGReSetPG();
        private void PGSwitchUpPG(object sender, RoutedEventArgs e) => PGService.PGSwitchUpPG();
        private void PGSwitchDownPG(object sender, RoutedEventArgs e) => PGService.PGSwitchDownPG();

        private void PGSwitchFramePG(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(PGFrameText.Text, out int frameIndex))
            {
                PGService.PGSwitchFramePG(frameIndex);
                return;
            }

            MessageBox1.Show(Application.Current.GetActiveWindow(), Properties.Resources.SetCorrectParameters, "ColorVision");
        }

        private void PGSendCmd(object sender, RoutedEventArgs e)
        {
            PGService.CustomPG(PGCmdMsg.Text);
        }

        public void Dispose()
        {
            PGService.DeviceStatusChanged -= PGService_DeviceStatusChanged;
            this.DisposeTimedButtonOperations();
        }
    }
}
