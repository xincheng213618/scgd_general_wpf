using ColorVision.Common.MVVM;
using ColorVision.Engine.Properties;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Local;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;

namespace ColorVision.UI.Tests;

public sealed class LicenseExpirationTests
{
    private static readonly DateTime Cutoff = new(2026, 9, 18, 12, 0, 0);

    [Theory]
    [InlineData("00112233445566778899aAbBcCdDeEfF")]
    [InlineData("CAM-00007")]
    public void ExpiryDialogDisplaysAndCopiesRawSnAndCanRetryWhenClipboardIsBusy(string sn)
    {
        WpfTestHost.Invoke(() =>
        {
            string? copied = null;
            bool busy = true;
            var info = new CameraLicenseExpiry(sn, Cutoff, Cutoff.AddMonths(-6), "SV6100_Camera", "SV6100");
            var dialog = new CameraLicenseExpiredWindow(info, new RelayCommand(_ => { }, _ => false), value =>
            {
                if (busy) throw new ExternalException("Clipboard in use");
                copied = value;
            });
            try
            {
                Assert.Equal(sn, dialog.SerialValue.Text);
                Assert.False(dialog.ManageButton.IsEnabled);
                Assert.Equal(Resources.ResourceManager.GetString("Camera_LicenseValidity"), dialog.ExpiryLabel.Text);
                Assert.Equal("2026-03-18  –  2026-09-18 12:00:00", dialog.ExpiryValue.Text);
                Assert.NotNull(dialog.QrImage.Source);
                Assert.True(ApplicationCommands.Copy.CanExecute(null, dialog));
                ApplicationCommands.Copy.Execute(null, dialog);
                Assert.Equal(Resources.TemplateBrowserCopyFailed, dialog.CopyLabel.Text);
                busy = false;
                ApplicationCommands.Copy.Execute(null, dialog);
                Assert.Equal(sn, copied);
                Assert.Equal(Resources.ResourceManager.GetString("Camera_LicenseSnCopied"), dialog.CopyLabel.Text);
            }
            finally { dialog.Close(); }
        });
    }

    [Fact]
    public void ExpiryDialogOpensManagementWithTheDisplayedCameraAndDialogOwner()
    {
        WpfTestHost.Invoke(() =>
        {
            const string sn = "00112233445566778899aAbBcCdDeEfF";
            Window? owner = null;
            var command = new RelayCommand(parameter => owner = DeviceService.ResolveCommandWindow(parameter));
            var info = new CameraLicenseExpiry(sn, Cutoff, Cutoff.AddDays(1), "SV6100_Camera", "SV6100");
            var dialog = new CameraLicenseExpiredWindow(info, command);
            try
            {
                Assert.Equal("SV6100_Camera", dialog.NameValue.Text);
                Assert.Equal("SV6100", dialog.ModelValue.Text);
                Assert.Equal("2026-09-18 12:00:00", dialog.ExpiryValue.Text);
                Assert.Equal(Resources.ResourceManager.GetString("Camera_LicenseExpiryTime"), dialog.ExpiryLabel.Text);
                Assert.True(dialog.ManageButton.IsEnabled);
                Assert.Equal(Resources.PhysicalCameraManager, dialog.ManageButton.Content);
                dialog.ManageButton.Command.Execute(dialog.ManageButton.CommandParameter);
                Assert.Same(dialog, owner);
                Assert.Equal(sn, Assert.IsType<CameraLicenseExpiredWindow>(owner).CameraCode);
            }
            finally { dialog.Close(); }
        });
    }
}
