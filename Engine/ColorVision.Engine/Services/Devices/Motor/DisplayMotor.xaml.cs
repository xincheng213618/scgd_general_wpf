#pragma warning disable CA1816
using ColorVision.Engine.Messages;
using ColorVision.Themes.Controls;
using ColorVision.UI;
using System;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.Motor
{
    /// <summary>
    /// DisplayMotor.xaml 的交互逻辑
    /// </summary>
    public partial class DisplayMotor : UserControl, IDisPlayControl,IDisposable
    {

        public DeviceMotor Device { get; set; }
        private MQTTMotor DeviceService { get => Device.DService;  }
        public string DisPlayName => Device.Config.Name;
        public string PersistenceKey => Device.Config.Code;

        public DisplayMotor(DeviceMotor device)
        {
            Device = device;
            InitializeComponent();
        }

        private void UserControl_Initialized(object sender, EventArgs e)
        {
            DataContext = Device;

            DeviceService_DeviceStatusChanged(sender, DeviceService.DeviceStatus);
            DeviceService.DeviceStatusChanged += DeviceService_DeviceStatusChanged;
            this.ApplyChangedSelectedColor(DisPlayBorder);
        }

        private void DeviceService_DeviceStatusChanged(object? sender, DeviceStatusType e)
        {
            MotorActions.Visibility = e == DeviceStatusType.Unauthorized ? Visibility.Collapsed : Visibility.Visible;
            switch (e)
            {
                case DeviceStatusType.Unauthorized:
                case DeviceStatusType.Closed:
                    ButtonSwitch.Content = Properties.Resources.Connect;
                    break;
                case DeviceStatusType.Opened:
                    ButtonSwitch.Content = Properties.Resources.Close;
                    break;
            }
        }

        public event RoutedEventHandler Selected;
        public event RoutedEventHandler Unselected;
        public event EventHandler SelectChanged;
        private bool _IsSelected;
        public bool IsSelected { get => _IsSelected; set { _IsSelected = value; SelectChanged?.Invoke(this, new RoutedEventArgs()); if (value) Selected?.Invoke(this, new RoutedEventArgs()); else Unselected?.Invoke(this, new RoutedEventArgs()); } }

        private void Open_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                if (button.Content.ToString() == Properties.Resources.Connect)
                {
                    if (ServicesHelper.ShowLicenseFailureIfUnauthorized(this, Device)) return;

                    var msgRecord = DeviceService.Open();
                    ServicesHelper.SendCommand(button, msgRecord);
                }
                else if (button.Content.ToString() == Properties.Resources.Close)
                {
                    var msgRecord = DeviceService.Close();
                    ServicesHelper.SendCommand(button, msgRecord);
                }
                else
                {
                    MessageBox1.Show(Application.Current.GetActiveWindow(),Properties.Resources.CommandSentPleaseWait,"ColorVision");
                }
            }
        }

        private void Move_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                if (int.TryParse(TextPos.Text ,out int pos))
                {
                    var msgRecord = DeviceService.Move(pos,CheckBoxIsAbs.IsChecked??true);
                    ServicesHelper.SendCommand(button, msgRecord);
                }
            }
        }

        private void GoHome_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                if (int.TryParse(TextPos.Text, out int pos))
                {
                    var msgRecord = DeviceService.GoHome();
                    ServicesHelper.SendCommand(button, msgRecord);
                }
            }
        }

        private async void GetPosition_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                var msgRecord = DeviceService.GetPosition();
                ServicesHelper.SendCommand(button, msgRecord);
                MsgRecordState state = await msgRecord.LegacyNotificationCompletion;
                if (state is MsgRecordState.Fail or MsgRecordState.Timeout)
                {
                    string? message = msgRecord.MsgReturn?.Message;
                    if (string.IsNullOrWhiteSpace(message))
                        message = state == MsgRecordState.Timeout ? Properties.Resources.Timeout : Properties.Resources.Failure;
                    MessageBox1.Show(Application.Current.GetActiveWindow(), message, "ColorVision");
                }
            }
        }

        private void Move1_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                if (double.TryParse(TextDiaphragm.Text, out double pos))
                {
                    var msgRecord = DeviceService.MoveDiaphragm(pos);
                    ServicesHelper.SendCommand(button, msgRecord);
                }
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                var msgRecord = DeviceService.Close();
                ServicesHelper.SendCommand(button, msgRecord);
            }
        }

        public void Dispose()
        {
            DeviceService.DeviceStatusChanged -= DeviceService_DeviceStatusChanged;
        }
    }
}
