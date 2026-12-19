using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Properties;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.UI;
using cvColorVision;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Interop;

namespace ColorVision.UI.Tests;

public sealed class PhyCameraManagerWindowTests
{
    [Fact]
    public void BothEntriesStartCenteredAtDefaultSizeWithoutReadingOrSavingPlacement()
    {
        WpfTestHost.Invoke(() =>
        {
            var previousConfig = ConfigService.Instance;
            var previousDao = SysResourceDao.Instance;
            var previousManager = PhyCameraManager.Current;
            var singleton = typeof(PhyCameraManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            var directory = Directory.CreateTempSubdirectory("cv-camera-window-");
            var owner = new Window { ShowInTaskbar = false };
            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                SysResourceDao.Instance = new SysResourceDao(new LocalTemplateStore(Path.Combine(directory.FullName, "test.db")), () => false);
                // Keep the shared camera collection and the process-wide MySQL subscription untouched.
                var manager = (PhyCameraManager)RuntimeHelpers.GetUninitializedObject(typeof(PhyCameraManager));
                manager.PhyCameras = [];
                typeof(PhyCameraManager).GetField("discoverySnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(manager, new cvCameraCSLib.CameraDiscoverySummary());
                singleton.SetValue(null, manager);

                var saved = PhyCameraManagerWindow.Config;
                saved.IsRestoreWindow = true;
                var oldBounds = (1550d, 980d, 135d, 87d, (int)WindowState.Maximized);
                (saved.Width, saved.Height, saved.Left, saved.Top, saved.WindowStates) = oldBounds;
                new WindowInteropHelper(owner).EnsureHandle();
                CheckPlacement(new PhyCameraManagerWindow { Owner = owner, AutoRefreshCameraStatus = false });
                CheckPlacement(new PhyCameraManagerWindow("CAM-001") { Owner = owner, AutoRefreshCameraStatus = false });

                void CheckPlacement(PhyCameraManagerWindow window)
                {
                    try
                    {
                        // The old placement hook ran on SourceInitialized. No Show or camera scan is needed.
                        new WindowInteropHelper(window).EnsureHandle();
                        Assert.Equal(Resources.PhysicalCameraManager, window.Title);
                        Assert.Equal(WindowStartupLocation.CenterOwner, window.WindowStartupLocation);
                        Assert.Equal(WindowState.Normal, window.WindowState);
                        Assert.Equal((900d, 600d), (window.Width, window.Height));
                        Assert.True(window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip);
                        window.Width = 1080;
                        window.Height = 720;
                        window.Left = 42;
                        window.Top = 36;
                    }
                    finally { window.Close(); }
                    Assert.Equal(oldBounds, (saved.Width, saved.Height, saved.Left, saved.Top, saved.WindowStates));
                }
            }
            finally
            {
                owner.Close();
                singleton.SetValue(null, previousManager);
                SysResourceDao.Instance = previousDao;
                ConfigService.SetInstance(previousConfig);
                foreach (var file in directory.EnumerateFiles()) file.Delete();
                directory.Delete();
            }
        });
    }
}
