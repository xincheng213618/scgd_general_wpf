using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using System;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

// Only display fields cross the dispatcher boundary. Do not retain the license payload.
public sealed record CameraLicenseExpiry(string? CameraCode, DateTime ExpiryDate, DateTime? CreateDate = null,
    string? DeviceName = null, string? CameraModel = null, bool IsExpired = true)
{
    public string Title => EngineLocalization.Get(IsExpired ? "Camera_LicenseExpiredTitle" : "Camera_LicenseExpiringTitle");

    public static CameraLicenseExpiry? GetReminder(PhyCamera camera, DateTime now)
    {
        // Empty bindings can have a default expiry timestamp even before a license is imported.
        if (camera.CameraLicenseModel is not { LiceType: 0, ExpiryDate: DateTime end } license ||
            string.IsNullOrWhiteSpace(license.LicenseValue) || string.IsNullOrWhiteSpace(camera.LicenseCameraCode) ||
            LicenseViewModel.GetStatus(end, now) == LicenseStatus.Normal) return null;

        return Create(camera, end, camera.Name, end <= now);
    }

    internal static CameraLicenseExpiry Create(PhyCamera? camera, DateTime end, string? deviceName, bool expired)
    {
        string? model = camera?.CameraLicenseModel?.Model;
        if (string.IsNullOrWhiteSpace(model) && camera?.Config?.CameraModel is { } configured && Enum.IsDefined(configured))
            model = configured.ToString();
        return new(camera?.LicenseCameraCode, end, camera?.CameraLicenseModel?.CreateDate, deviceName?.Trim(), model?.Trim(), expired);
    }

    public void ShowDetails() => CameraLicenseExpiredWindowCoordinator.Show(null, this);
}

internal sealed class LocalCameraLicenseException(CameraLicenseExpiry? expiry) : InvalidOperationException(
    expiry == null ? Properties.Resources.DeviceStatusUnauthorized : Properties.Resources.LicenseListTagExpired)
{
    internal CameraLicenseExpiry? Expiry { get; } = expiry;
}

internal static class LocalCameraLicense
{
    internal static void EnsureAvailable(DateTime? expiryDate, bool skipValidation, DateTime now, PhyCamera? camera = null, string? deviceName = null)
    {
        // Use the expiry shown by physical camera management; do not decode or validate the license payload.
        if (skipValidation || expiryDate > now) return;
        if (expiryDate == null) throw new LocalCameraLicenseException(null);

        throw new LocalCameraLicenseException(CameraLicenseExpiry.Create(camera, expiryDate.Value, deviceName, expired: true));
    }
}
