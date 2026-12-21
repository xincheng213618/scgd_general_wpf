using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Notifications;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class NotificationTests
{
    [Fact]
    public void OnlyCameraLicensesWithKnownExpiryInsideTheReminderWindowAppear()
    {
        using var workspace = new CalibrationTestWorkspace();
        var camera = workspace.CreateCamera("CAM-01");
        DateTime now = new(2026, 9, 10, 12, 0, 0);
        var license = new LicenseModel { ExpiryDate = now };
        camera.CameraLicenseModel = license;
        Assert.Null(CameraLicenseExpiry.GetReminder(camera, now));
        license.LicenseValue = "opaque";
        license.LiceType = 1;
        Assert.Null(CameraLicenseExpiry.GetReminder(camera, now));
        license.LiceType = 0;
        license.ExpiryDate = null;
        Assert.Null(CameraLicenseExpiry.GetReminder(camera, now));
        license.ExpiryDate = now.AddDays(30);
        Assert.Null(CameraLicenseExpiry.GetReminder(camera, now));
        Assert.False(CameraLicenseExpiry.GetReminder(camera, now.AddSeconds(1))!.IsExpired);
        Assert.True(CameraLicenseExpiry.GetReminder(camera, license.ExpiryDate.Value)!.IsExpired);
    }

    [Fact]
    public void DismissalSurvivesDirectoryReloadAndRenewalRemovesTheOldReminder()
    {
        using var workspace = new CalibrationTestWorkspace();
        WpfTestHost.Invoke(() =>
        {
            var camera = workspace.CreateCamera("CAM-02");
            var cameras = new ObservableCollection<PhyCamera>();
            DateTime now = DateTime.Now;
            camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = now.AddDays(3) };
            using var center = new NotificationCenter(cameras);
            cameras.Add(camera);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            center.DismissCommand.Execute(Assert.Single(center.Items));
            cameras.Clear();
            cameras.Add(camera);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.Empty(center.Items);
            Assert.Equal(0, center.UnreadCount);

            camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = now.AddDays(-1) };
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.True(Assert.Single(center.Items).License.IsExpired);
            Assert.Equal(1, center.UnreadCount);
            camera.CameraLicenseModel = new LicenseModel { LicenseValue = "renewed", ExpiryDate = now.AddMonths(6) };
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.Empty(center.Items);
            Assert.False(center.ClearAllCommand.CanExecute(null));
        });
    }

    [Fact]
    public void OpeningOneMessageShowsItsSnAndOnlyMarksThatMessageRead()
    {
        using var workspace = new CalibrationTestWorkspace();
        WpfTestHost.Invoke(() =>
        {
            var soon = workspace.CreateCamera("CAM-03");
            var expired = workspace.CreateCamera("CAM-04");
            soon.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = DateTime.Now.AddDays(3) };
            expired.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = DateTime.Now.AddDays(-1) };
            var duplicate = workspace.CreateCamera("cam-04");
            duplicate.CameraLicenseModel = expired.CameraLicenseModel;
            using var center = new NotificationCenter([soon, expired, duplicate]);
            var panel = new NotificationPanel { DataContext = center };
            var bell = new NotificationBell { DataContext = center };
            panel.Measure(new Size(290, 500));
            panel.Arrange(new Rect(0, 0, 290, 500));
            panel.UpdateLayout();
            bell.UpdateLayout();
            Assert.Equal(2, panel.Notifications.Items.Count);
            Assert.Equal(2, center.UnreadCount);
            Assert.True(center.Items[0].License.IsExpired);
            try
            {
                center.OpenCommand.Execute(center.Items[1]);
                center.OpenCommand.Execute(center.Items[1]);
                var dialog = Assert.Single(Application.Current.Windows.OfType<CameraLicenseExpiredWindow>());
                Assert.Equal(soon.Code, dialog.SerialValue.Text);
                Assert.Equal(center.Items[1].License.Title, dialog.Heading.Text);
                Assert.Equal(1, center.UnreadCount);
                Assert.Equal(NotificationText.Unread(1), bell.ToolTip);
                Assert.True(center.Items[0].IsUnread);
                Assert.False(center.Items[1].IsUnread);
                center.ClearAllCommand.Execute(null);
                center.Refresh();
                Assert.Empty(panel.Notifications.Items);
                Assert.Equal(NotificationText.Title, bell.ToolTip);
            }
            finally
            {
                foreach (var window in Application.Current.Windows.OfType<CameraLicenseExpiredWindow>().Where(w => w.CameraCode == soon.Code).ToArray())
                    window.Close();
            }
        });
    }
}
