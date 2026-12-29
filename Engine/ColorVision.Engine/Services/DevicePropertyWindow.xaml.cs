using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Themes;
using ColorVision.UI;
using System;
using System.Windows;

namespace ColorVision.Engine.Services
{
    public partial class DevicePropertyWindow : Window
    {
        internal DevicePropertyWindow(DeviceService device)
        {
            InitializeComponent();
            MaxWidth = Math.Min(720, SystemParameters.WorkArea.Width * 0.9);
            MaxHeight = SystemParameters.WorkArea.Height * 0.9;
            DeviceTitle.Text = string.IsNullOrWhiteSpace(device.Name) ? Properties.Resources.Property : device.Name;
            DeviceCode.Text = device.Code ?? string.Empty;
            DeviceCode.Visibility = string.IsNullOrWhiteSpace(device.Code) ? Visibility.Collapsed : Visibility.Visible;
            DeviceActions.Content = device;
            string[] excluded = device is DeviceSpectrum
                ? [nameof(ServiceObjectBase.DeleteCommand), nameof(DeviceSpectrum.OpenCalibrationGroupWindowCommand), nameof(DeviceSpectrum.OpenSpectrumCorrectionCommand)]
                : [nameof(ServiceObjectBase.DeleteCommand)];
            PropertyEditorHelper.ConfigureCommandCards(DeviceContent, (Style)FindResource("DeviceActionCard"), excluded);
            DeviceContent.Content = device.GetDeviceInfo();
            this.ApplyCaption();
        }
    }
}
