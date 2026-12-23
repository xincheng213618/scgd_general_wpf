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
using System.Windows.Controls;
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
    public void EachReminderLastsUntilTheNextBoundaryForTheSameExpiry()
    {
        using var workspace = new CalibrationTestWorkspace();
        var camera = workspace.CreateCamera("CAM-STAGES");
        DateTime expiry = new(2026, 9, 10, 12, 31, 0);
        camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque", ExpiryDate = expiry };
        var config = new ConfigHandler { ConfigFilePath = Path.Combine(workspace.Root, "settings.json") };
        var preferences = config.GetRequiredService<NotificationConfig>();
        CameraNotification At(DateTime now) => CameraNotification.ForLicense(CameraLicenseExpiry.GetReminder(camera, now)!, now);

        var current = At(expiry.AddDays(-30).AddSeconds(1));
        Assert.Equal(NotificationText.RemindAtSevenDays, current.MuteText);
        var boundaries = new[]
        {
            (7, NotificationText.RemindAtOneDay),
            (1, NotificationText.RemindAtExpiry),
            (0, NotificationText.MuteExpired)
        };
        foreach (var (days, action) in boundaries)
        {
            Assert.True(preferences.TryMute(current.Key, config));
            DateTime boundary = expiry.AddDays(-days);
            Assert.True(preferences.IsMuted(At(boundary.AddSeconds(-1)).Key));
            current = At(boundary);
            Assert.False(preferences.IsMuted(current.Key));
            Assert.Equal(action, current.MuteText);
        }
        Assert.True(preferences.TryMute(current.Key, config));
        Assert.True(preferences.IsMuted(At(expiry.AddYears(1)).Key));
    }

    [Fact]
    public void OnlyAnExplicitSavedChoiceSurvivesRestartAndRenewalRestoresTheReminder()
    {
        using var workspace = new CalibrationTestWorkspace();
        WpfTestHost.Invoke(() =>
        {
            string path = Path.Combine(workspace.Root, "settings.json");
            var camera = workspace.CreateCamera("CAM-MUTE");
            var other = workspace.CreateCamera("CAM-OTHER");
            DateTime end = DateTime.Now.AddDays(18);
            camera.CameraLicenseModel = new LicenseModel { LicenseValue = "opaque-license", ExpiryDate = end };
            other.CameraLicenseModel = new LicenseModel { LicenseValue = "other", ExpiryDate = end };
            var cameras = new ObservableCollection<PhyCamera> { camera, other };
            using (var center = new NotificationCenter(cameras, new ConfigHandler { ConfigFilePath = path }))
            {
                var item = Assert.Single(center.Items, item => item.CameraCode == camera.Code);
                Assert.Contains(NotificationText.DaysRemaining(18), item.Description);
                var panel = new NotificationPanel { DataContext = center };
                panel.Measure(new Size(290, 500));
                panel.Arrange(new Rect(0, 0, 290, 500));
                panel.UpdateLayout();
                var card = Assert.IsType<ContentPresenter>(panel.Notifications.ItemContainerGenerator.ContainerFromItem(item));
                var button = Assert.IsType<Button>(card.ContentTemplate.FindName("MuteButton", card));
                Assert.Equal(Visibility.Visible, button.Visibility);
                Assert.Equal(NotificationText.RemindAtSevenDays, Assert.IsType<TextBlock>(button.Content).Text);

                File.WriteAllText(path, "{");
                button.Command.Execute(button.CommandParameter);
                Assert.Equal(NotificationText.SaveFailed, center.SaveError);
                Assert.Equal(2, center.UnreadCount);
                File.WriteAllText(path, "{}");
                button.Command.Execute(button.CommandParameter);
                Assert.Null(center.SaveError);
                Assert.Equal(other.Code, Assert.Single(center.Items).CameraCode);
                center.ClearAllCommand.Execute(null);
                Assert.Empty(center.Items);
            }

            Assert.DoesNotContain("opaque-license", File.ReadAllText(path));
            var saved = new ConfigHandler { ConfigFilePath = path };
            saved.LoadConfigs();
            using var restarted = new NotificationCenter(cameras, saved);
            var visible = Assert.Single(restarted.Items);
            Assert.Equal(other.Code, visible.CameraCode);
            Assert.True(visible.IsUnread);
            other.CameraLicenseModel = new LicenseModel { LicenseValue = "other", ExpiryDate = end.AddDays(1) };
            restarted.MuteCommand.Execute(visible);
            Assert.Equal(end.AddDays(1), Assert.Single(restarted.Items).License!.ExpiryDate);
            camera.CameraLicenseModel = new LicenseModel { LicenseValue = "renewed", ExpiryDate = end.AddDays(1) };
            restarted.Refresh();
            Assert.Equal(2, restarted.UnreadCount);
        });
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
            var config = new ConfigHandler();
            using var center = new NotificationCenter(cameras, config);
            cameras.Add(camera);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            center.DismissCommand.Execute(Assert.Single(center.Items));
            cameras.Clear();
            cameras.Add(camera);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.Empty(center.Items);
            Assert.Equal(0, center.UnreadCount);
            using (var nextSession = new NotificationCenter(cameras, config))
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
                using var center = new NotificationCenter([camera], new ConfigHandler { ConfigFilePath = Path.Combine(workspace.Root, "settings.json") });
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
                var card = Assert.IsType<ContentPresenter>(panel.Notifications.ItemContainerGenerator.ContainerFromItem(usb));
                var title = Assert.IsType<TextBlock>(card.ContentTemplate.FindName("Title", card));
                Assert.Equal(NotificationText.Usb2Title, title.Text);
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Button>(card.ContentTemplate.FindName("MuteButton", card)).Visibility);
                center.DismissCommand.Execute(usb);
                Connect(serial, 2);
                Assert.NotNull(Assert.Single(center.Items).License);
                Connect(serial, 3);
                Assert.Equal("USB 3.0", camera.DetectedTransport);
                Connect(serial, 2);
                Assert.Equal(2, center.UnreadCount);
                Connect(serial, null);
                Assert.NotNull(Assert.Single(center.Items).License);
                center.MuteCommand.Execute(center.Items[0]);
                Connect(serial, 2);
                Assert.Equal(NotificationText.Usb2Title, Assert.Single(center.Items).Title);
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
            using var center = new NotificationCenter([camera], new ConfigHandler());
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
            using var center = new NotificationCenter([soon, expired, duplicate], new ConfigHandler());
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
