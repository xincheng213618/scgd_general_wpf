using ColorVision.Common.MVVM;
using ColorVision.UI.Authorizations;
using System;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal static class CameraLicenseExpiredWindowCoordinator
{
    internal static void Show(DeviceCamera? device, CameraLicenseExpiry expiry)
    {
        if (Application.Current is not { } app || app.Dispatcher.HasShutdownStarted) return;

        // The UI dispatcher serializes requests. WPF removes closed windows from this collection.
        bool userRequested = device == null;
        string? code = expiry.CameraCode?.Trim();
        foreach (Window window in app.Windows)
        {
            if (window is not CameraLicenseExpiredWindow { IsVisible: true } existing) continue;
            bool matches = string.IsNullOrEmpty(code)
                ? ReferenceEquals(existing.SourceDevice, device)
                : string.Equals(existing.CameraCode?.Trim(), code, StringComparison.OrdinalIgnoreCase);
            if (!matches) continue;

            existing.Emphasize(expiry);
            if (userRequested)
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
            }
            return;
        }

        var openManager = device?.OpenPhyCameraMangerCommand ?? new RelayCommand(parameter =>
        {
            AccessControl.Demand("physical-camera.manage", PermissionMode.Administrator, code);
            if (parameter is CameraLicenseExpiredWindow alert) alert.OpenManager();
        }, _ => AccessControl.Evaluate("physical-camera.manage", PermissionMode.Administrator, code).Allowed);
        var dialog = new CameraLicenseExpiredWindow(expiry, openManager) { ShowActivated = userRequested };
        if (app.MainWindow is { IsVisible: true } main && main is not CameraLicenseExpiredWindow) dialog.Owner = main;
        if (string.IsNullOrEmpty(code)) dialog.SourceDevice = device;
        dialog.Show();
    }
}
