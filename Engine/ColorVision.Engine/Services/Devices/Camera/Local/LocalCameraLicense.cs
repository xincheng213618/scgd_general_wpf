using ColorVision.Engine.Services.PhyCameras;
using System;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

// Only display fields cross the dispatcher boundary. Do not retain the license payload.
internal sealed record CameraLicenseExpiry(string? CameraCode, DateTime ExpiryDate, DateTime? CreateDate = null,
    string? DeviceName = null, string? CameraModel = null);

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

        string? model = camera?.CameraLicenseModel?.Model;
        if (string.IsNullOrWhiteSpace(model) && camera?.Config?.CameraModel is { } configured && Enum.IsDefined(configured))
            model = configured.ToString();
        throw new LocalCameraLicenseException(new CameraLicenseExpiry(camera?.LicenseCameraCode, expiryDate.Value,
            camera?.CameraLicenseModel?.CreateDate, deviceName?.Trim(), model?.Trim()));
    }
}
