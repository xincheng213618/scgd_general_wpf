using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Themes;
using QRCoder;
using QRCoder.Xaml;
using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal partial class CameraLicenseExpiredWindow : Window
{
    internal string? CameraCode { get; }
    internal DeviceCamera? SourceDevice { get; set; }
    private readonly Action<string> copyText;
    private CameraLicenseExpiry? displayedExpiry;

    internal CameraLicenseExpiredWindow(CameraLicenseExpiry expiry, ICommand openManager, Action<string>? copyText = null)
    {
        CameraCode = expiry.CameraCode;
        this.copyText = copyText ?? Clipboard.SetText;
        InitializeComponent();
        this.ApplyCaption();
        ManageButton.Command = openManager;
        ManageButton.CommandParameter = this;
        SetCameraInfo(expiry);
        if (string.IsNullOrWhiteSpace(CameraCode))
        {
            SerialPanel.Visibility = QrPanel.Visibility = CopyButton.Visibility = Visibility.Collapsed;
            Guidance.Text = EngineLocalization.Get("Camera_LicenseMissingSn");
            return;
        }

        SerialValue.Text = CameraCode;
        AutomationProperties.SetName(SerialValue, CameraCode);
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(CameraCode, QRCodeGenerator.ECCLevel.Q);
            using var qr = new XamlQRCode(data);
            var image = qr.GetGraphic(new Size(QrImage.Width, QrImage.Height), Brushes.Black, Brushes.White, true);
            image.Freeze();
            QrImage.Source = image;
        }
        catch (Exception ex)
        {
            MQTTServiceBase.log.Warn("Could not render the camera SN QR code.", ex);
            QrPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void SetCameraInfo(CameraLicenseExpiry expiry)
    {
        if (displayedExpiry == expiry) return;
        displayedExpiry = expiry;
        Heading.Text = expiry.Title;
        CameraInfo.Visibility = string.IsNullOrWhiteSpace(expiry.DeviceName) && string.IsNullOrWhiteSpace(expiry.CameraModel)
            ? Visibility.Collapsed : Visibility.Visible;
        NameValue.Text = string.IsNullOrWhiteSpace(expiry.DeviceName) ? "—" : expiry.DeviceName;
        ModelValue.Text = string.IsNullOrWhiteSpace(expiry.CameraModel) ? "—" : expiry.CameraModel;

        // Match physical camera management's date range, omitting absent or inconsistent start dates.
        bool hasStart = expiry.CreateDate > DateTime.MinValue && expiry.CreateDate <= expiry.ExpiryDate;
        ExpiryLabel.Text = EngineLocalization.Get(hasStart ? "Camera_LicenseValidity" : "Camera_LicenseExpiryTime");
        ExpiryValue.Text = hasStart
            ? FormattableString.Invariant($"{expiry.CreateDate:yyyy-MM-dd}  –  {expiry.ExpiryDate:yyyy-MM-dd HH:mm:ss}")
            : expiry.ExpiryDate.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    internal void OpenManager()
    {
        if (OwnedWindows.OfType<PhyCameraManagerWindow>().FirstOrDefault() is { } current)
        {
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.SelectRequestedCamera();
            current.Activate();
            return;
        }

        // Keep the displayed SN across device rebindings and avoid an SDK scan during a measurement.
        new PhyCameraManagerWindow(CameraCode ?? string.Empty) { Owner = this, AutoRefreshCameraStatus = false }.Show();
    }

    internal void Emphasize(CameraLicenseExpiry expiry)
    {
        SetCameraInfo(expiry);
        // A burst of requests shares a single pulse. Leave focus with the operator.
        if (AttentionOutline.HasAnimatedProperties) return;
        var pulse = new DoubleAnimation(0.9, 0, TimeSpan.FromMilliseconds(720));
        pulse.Completed += (_, _) => AttentionOutline.BeginAnimation(OpacityProperty, null);
        AttentionOutline.BeginAnimation(OpacityProperty, pulse);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var area = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        MaxWidth = Math.Min(MaxWidth, area.Width / dpi.DpiScaleX);
        MaxHeight = Math.Min(MaxHeight, area.Height / dpi.DpiScaleY);
    }

    private void Copy_CanExecute(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = !string.IsNullOrWhiteSpace(CameraCode);

    private void Copy_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CameraCode)) return;
        try
        {
            copyText(CameraCode);
            CopyIcon.Text = "\uE73E";
            CopyLabel.Text = EngineLocalization.Get("Camera_LicenseSnCopied");
        }
        catch (ExternalException)
        {
            CopyIcon.Text = "\uE8C8";
            CopyLabel.Text = Properties.Resources.TemplateBrowserCopyFailed;
        }
    }
}
