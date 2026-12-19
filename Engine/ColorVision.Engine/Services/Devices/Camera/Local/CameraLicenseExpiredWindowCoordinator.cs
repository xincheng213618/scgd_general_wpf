using System;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal static class CameraLicenseExpiredWindowCoordinator
{
    internal static void Show(DeviceCamera device, CameraLicenseExpiry expiry, Func<CameraLicenseExpiredWindow>? createWindow = null)
    {
        if (Application.Current is not { } app || app.Dispatcher.HasShutdownStarted) return;

        // The UI dispatcher serializes requests. WPF removes closed windows from this collection.
        string? code = expiry.CameraCode?.Trim();
        foreach (Window window in app.Windows)
        {
            if (window is not CameraLicenseExpiredWindow { IsVisible: true } existing) continue;
            bool matches = string.IsNullOrEmpty(code)
                ? ReferenceEquals(existing.SourceDevice, device)
                : string.Equals(existing.CameraCode?.Trim(), code, StringComparison.OrdinalIgnoreCase);
            if (!matches) continue;

            // Do not steal focus from a running inspection or an open management window.
            existing.Emphasize(expiry);
            return;
        }

        var dialog = createWindow?.Invoke() ?? new CameraLicenseExpiredWindow(expiry, device.OpenPhyCameraMangerCommand);
        if (app.MainWindow is { IsVisible: true } main && main is not CameraLicenseExpiredWindow) dialog.Owner = main;
        if (string.IsNullOrEmpty(code)) dialog.SourceDevice = device;
        dialog.Show();
    }
}
