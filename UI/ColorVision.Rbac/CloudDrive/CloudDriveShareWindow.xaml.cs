using LocalizedText = global::ColorVision.Rbac.DisplayText;
using ColorVision.Themes;
using QRCoder;
using QRCoder.Xaml;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.Rbac.CloudDrive;

internal partial class CloudDriveShareWindow : Window
{
    private readonly CloudDriveItem _item;

    public CloudDriveShareWindow(CloudDriveItem item)
    {
        _item = item;
        InitializeComponent();
        DataContext = item;
        this.ApplyCaption();
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(item.ShareUrl, QRCodeGenerator.ECCLevel.Q);
        using var qr = new XamlQRCode(data);
        var image = qr.GetGraphic(new Size(160, 160), Brushes.Black, Brushes.White, true);
        image.Freeze();
        QrImage.Source = image;
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => UseShare(() =>
    {
        Clipboard.SetText(_item.ShareUrl);
        ShareStatus.Text = LocalizedText.Get("分享链接已复制，可发送给其他人。");
    });

    private void Open_Click(object sender, RoutedEventArgs e) =>
        UseShare(() => Process.Start(new ProcessStartInfo(_item.ShareUrl) { UseShellExecute = true }));

    private void UseShare(Action action)
    {
        if (!_item.CanShare)
        {
            ShareStatus.Text = LocalizedText.Get("分享已过期");
            _item.RefreshShareAvailability();
            return;
        }
        try { action(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }
}
