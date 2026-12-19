using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class CameraLicenseExpiredWindowCoordinatorTests
{
    private static readonly DateTime Expiry = new(2026, 9, 18, 12, 0, 0);

    [Fact]
    public void RepeatedFlowFailuresShareOneModelessWindowUntilItCloses()
    {
        WpfTestHost.Invoke(() =>
        {
            using var dialogs = new Dialogs();
            var first = Device();
            var second = Device();
            dialogs.Request(first, "Cam-001", Expiry);
            var original = Assert.Single(dialogs.Created);
            Assert.True(original.IsVisible);
            Assert.False(original.ShowActivated);

            for (int i = 0; i < 7; i++) dialogs.Request(second, " cam-001 ", Expiry.AddMinutes(i));
            Assert.Same(original, Assert.Single(dialogs.Created));
            Assert.Equal("Cam-001", original.SerialValue.Text);
            Assert.Equal("2026-09-18 12:06:00", original.ExpiryValue.Text);

            original.Close();
            dialogs.Request(first, "Cam-001", Expiry);
            Assert.Equal(2, dialogs.Created.Count);
            Assert.False(original.IsVisible);
            Assert.True(dialogs.Created[1].IsVisible);
        });
    }

    [Fact]
    public void DistinctSerialsStaySeparateAndMissingSerialsUseDeviceIdentity()
    {
        WpfTestHost.Invoke(() =>
        {
            using var dialogs = new Dialogs();
            var first = Device();
            var second = Device();
            dialogs.Request(first, null, Expiry);
            dialogs.Request(first, " ", Expiry.AddDays(1));
            dialogs.Request(second, null, Expiry);
            dialogs.Request(first, "Cam-001", Expiry);
            dialogs.Request(first, "Cam-002", Expiry);
            dialogs.Request(second, "CAM-001", Expiry.AddDays(2));

            Assert.Equal(4, dialogs.Created.Count);
            Assert.Equal("2026-09-19 12:00:00", dialogs.Created[0].ExpiryValue.Text);
            Assert.Equal("2026-09-18 12:00:00", dialogs.Created[1].ExpiryValue.Text);
            Assert.Equal("2026-09-20 12:00:00", dialogs.Created[2].ExpiryValue.Text);
            Assert.Equal("2026-09-18 12:00:00", dialogs.Created[3].ExpiryValue.Text);
        });
    }

    private static DeviceCamera Device() => (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));

    private sealed class Dialogs : IDisposable
    {
        internal List<CameraLicenseExpiredWindow> Created { get; } = [];

        internal void Request(DeviceCamera device, string? code, DateTime expiry)
        {
            // A regression to ShowDialog must fail the visibility check rather than hang the test host.
            var guard = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(Dispose));
            try
            {
                var info = new CameraLicenseExpiry(code, expiry);
                CameraLicenseExpiredWindowCoordinator.Show(device, info, () =>
                {
                    var window = new CameraLicenseExpiredWindow(info, new RelayCommand(_ => { }))
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -16000, Top = -16000, Opacity = 0
                    };
                    Created.Add(window);
                    return window;
                });
            }
            finally { guard.Abort(); }
        }

        public void Dispose()
        {
            foreach (var dialog in Created)
                if (dialog.IsVisible) dialog.Close();
        }
    }
}
