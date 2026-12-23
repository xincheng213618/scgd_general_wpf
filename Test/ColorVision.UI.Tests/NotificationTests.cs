using AvalonDock;
using AvalonDock.Serializer.Xml;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Notifications;
using ColorVision.Solution.Workspace;
using cvColorVision;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class NotificationTests
{
    [Fact]
    public void StartupUsesCurrentRemindersAndLaterChangesOnlyCloseAnEmptyPanel()
    {
        using var workspace = new CalibrationTestWorkspace();
        WpfTestHost.Invoke(() =>
        {
            var previous = (WorkspaceManager.LayoutManager, WorkspaceManager.layoutRoot,
                WorkspaceManager.LayoutDocumentPane, WorkspaceManager.DealyLoad);
            var cameras = PhyCameraManager.GetInstance().PhyCameras;
            var camera = workspace.CreateCamera("CAM-STARTUP");
            var second = workspace.CreateCamera("CAM-LATER");
            var provider = new NotificationPanelProvider();
            var meta = Assert.Single(provider.GetStatusBarIconMetadata());

            DockLayoutManager Start(string savedLayout)
            {
                var layout = new DockLayoutManager(new DockingManager());
                WorkspaceManager.LayoutManager = layout;
                WorkspaceManager.DealyLoad = [];
                provider.RegisterPanels();
                layout.RestoreLayout(new StringReader(savedLayout));
                foreach (var action in WorkspaceManager.DealyLoad) action();
                WorkspaceManager.DealyLoad.Clear();
                return layout;
            }

            try
            {
                var dock = new DockingManager();
                var old = new DockLayoutManager(dock);
                old.RegisterPanel(meta.Id, new object(), meta.Name, PanelPosition.Right);
                old.ShowPanel(meta.Id);
                using var open = new StringWriter();
                new XmlLayoutSerializer(dock).Serialize(open);
                old.TogglePanel(meta.Id);
                using var hidden = new StringWriter();
                new XmlLayoutSerializer(dock).Serialize(hidden);

                var layout = Start(open.ToString());
                Assert.False(layout.IsPanelVisible(meta.Id));
                camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = DateTime.Now.AddDays(-1) };
                cameras.Add(camera);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                var bell = Assert.IsType<NotificationBell>(meta.ContentFactory!());
                var center = Assert.IsType<NotificationCenter>(bell.DataContext);
                Assert.Equal(1, center.UnreadCount);
                Assert.False(layout.IsPanelVisible(meta.Id));

                layout = Start(hidden.ToString());
                Assert.True(layout.IsPanelVisible(meta.Id));
                second.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = DateTime.Now.AddDays(1) };
                cameras.Add(second);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                center.DismissCommand.Execute(center.Items.Single(item => item.CameraCode == second.Code));
                Assert.True(layout.IsPanelVisible(meta.Id));
                layout.TogglePanel(meta.Id);
                camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = DateTime.Now.AddDays(5) };
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.False(layout.IsPanelVisible(meta.Id));
                bell.Command.Execute(null);
                Assert.True(layout.IsPanelVisible(meta.Id));
                center.DismissCommand.Execute(Assert.Single(center.Items));
                Assert.False(layout.IsPanelVisible(meta.Id));

                camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = DateTime.Now.AddDays(-2) };
                bell.Command.Execute(null);
                Assert.True(layout.IsPanelVisible(meta.Id));
                center.ClearAllCommand.Execute(null);
                Assert.False(layout.IsPanelVisible(meta.Id));
            }
            finally
            {
                cameras.Remove(camera);
                cameras.Remove(second);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                (WorkspaceManager.LayoutManager, WorkspaceManager.layoutRoot,
                    WorkspaceManager.LayoutDocumentPane, WorkspaceManager.DealyLoad) = previous;
            }
        });
    }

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
            using (var nextSession = new NotificationCenter(cameras))
                Assert.Equal(1, nextSession.UnreadCount);

            camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = now.AddDays(-1) };
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.True(Assert.Single(center.Items).IsExpired);
            Assert.Equal(1, center.UnreadCount);
            camera.CameraLicenseModel = new LicenseModel { LicenseValue = "renewed", ExpiryDate = now.AddMonths(6) };
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.Empty(center.Items);
            Assert.False(center.ClearAllCommand.CanExecute(null));
        });
    }

    [Fact]
    public void UsbReminderTracksTheOpenedCameraAndIsIndependentFromLicenseDismissal()
    {
        using var workspace = new CalibrationTestWorkspace();
        WpfTestHost.Invoke(() =>
        {
            const string serial = "HK-LOCAL-01";
            var camera = workspace.CreateCamera(Common.Utilities.Tool.GetMD5(serial));
            camera.Config.CameraModel = CameraModel.HK_USB;
            camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = DateTime.Now.AddDays(5) };
            var manager = PhyCameraManager.GetInstance();
            manager.PhyCameras.Add(camera);
            try
            {
                using var center = new NotificationCenter([camera]);
                void Connect(string id, int? version)
                {
                    manager.ReportOpenedUsbVersion(CameraModel.HK_USB, id, version);
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                }

                Connect("another-camera", 2);
                Assert.Single(center.Items);
                Connect(serial, 2);
                Assert.Equal("USB 2.0", camera.DetectedTransport);
                Assert.Equal(2, center.UnreadCount);
                var usb = Assert.Single(center.Items, item => item.Title == NotificationText.Usb2Title);
                Assert.Equal(serial, usb.Serial);
                Assert.Equal(NotificationText.Usb2Advice, usb.Description);
                var panel = new NotificationPanel { DataContext = center };
                panel.Measure(new Size(290, 500));
                panel.Arrange(new Rect(0, 0, 290, 500));
                panel.UpdateLayout();
                var card = Assert.IsType<System.Windows.Controls.ContentPresenter>(
                    panel.Notifications.ItemContainerGenerator.ContainerFromItem(usb));
                var title = Assert.IsType<System.Windows.Controls.TextBlock>(card.ContentTemplate.FindName("Title", card));
                Assert.Equal(NotificationText.Usb2Title, title.Text);
                center.DismissCommand.Execute(usb);
                Connect(serial, 2);
                Assert.NotNull(Assert.Single(center.Items).License);
                Connect(serial, 3);
                Assert.Equal("USB 3.0", camera.DetectedTransport);
                Connect(serial, 2);
                Assert.Equal(2, center.UnreadCount);
                Connect(serial, null);
                Assert.NotNull(Assert.Single(center.Items).License);
            }
            finally { manager.PhyCameras.Remove(camera); }
        });
    }

    [Fact]
    public void DiscoveryOnlyWarnsForKnownUsb2AndClearsWhenTheCameraDisappears()
    {
        using var workspace = new CalibrationTestWorkspace();
        WpfTestHost.Invoke(() =>
        {
            var camera = workspace.CreateCamera("QHY-01");
            camera.Config.CameraModel = CameraModel.QHY_USB;
            using var center = new NotificationCenter([camera]);
            var scan = new cvCameraCSLib.CameraDiscoverySummary();
            scan.Models.Add(new() { CameraModel = CameraModel.QHY_USB, Success = true });
            var observation = new cvCameraCSLib.CameraDiscoveryItem
            {
                CameraModel = CameraModel.QHY_USB, MD5Id = camera.Code, CameraId = "physical-01", Transport = "USB"
            };
            scan.Cameras.Add(observation);
            void Publish()
            {
                PhyCameraManager.ApplyDiscoveryStatus(scan, [camera]);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            }
            Publish();
            Assert.Empty(center.Items);
            observation.UsbVersion = 2;
            Publish();
            Assert.Equal(NotificationText.Usb2Title, Assert.Single(center.Items).Title);
            observation.UsbVersion = 3;
            Publish();
            Assert.Empty(center.Items);
            observation.UsbVersion = 2;
            Publish();
            Assert.Equal(1, center.UnreadCount);
            scan.Cameras.Clear();
            Publish();
            Assert.Empty(center.Items);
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
            Assert.True(center.Items[0].IsExpired);
            try
            {
                center.OpenCommand.Execute(center.Items[1]);
                center.OpenCommand.Execute(center.Items[1]);
                var dialog = Assert.Single(Application.Current.Windows.OfType<CameraLicenseExpiredWindow>());
                Assert.Equal(soon.Code, dialog.SerialValue.Text);
                Assert.Equal(center.Items[1].Title, dialog.Heading.Text);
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
