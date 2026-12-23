using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using System;

namespace ColorVision.Notifications;

internal sealed record CameraNotification(NotificationKey Key, string CameraCode, string? CameraLabel,
    string Serial, string Description, string? ActionText)
{
    public CameraLicenseExpiry? License { get; init; }
    public string? MuteText { get; init; }
    public bool IsUnread { get; init; } = true;
    public bool IsExpired => License?.IsExpired == true;
    public string Title => License?.Title ?? NotificationText.Usb2Title;

    internal static CameraNotification ForLicense(CameraLicenseExpiry license, DateTime now)
    {
        string code = license.CameraCode!;
        var remaining = license.ExpiryDate - now;
        var (stage, action) = remaining.TotalDays switch
        {
            <= 0 => ("expired", NotificationText.MuteExpired),
            <= 1 => ("1d", NotificationText.RemindAtExpiry),
            <= 7 => ("7d", NotificationText.RemindAtOneDay),
            _ => ("30d", NotificationText.RemindAtSevenDays)
        };
        var key = new NotificationKey($"CameraLicense:{code.ToUpperInvariant()}",
            FormattableString.Invariant($"{license.ExpiryDate.Ticks}:{stage}"));
        string description = NotificationText.Expiry(license.ExpiryDate);
        if (!license.IsExpired)
        {
            string countdown = remaining.TotalDays <= 1 ? NotificationText.WithinOneDay
                : NotificationText.DaysRemaining((int)Math.Ceiling(remaining.TotalDays));
            description = $"{countdown}\n{description}";
        }
        return new(key, code, license.CameraModel, code, description, NotificationText.Details)
        {
            License = license,
            MuteText = action
        };
    }

    internal static CameraNotification ForUsb2(PhyCamera camera) =>
        new(new NotificationKey($"Usb2:{camera.Code.ToUpperInvariant()}", string.Empty),
            camera.Code, camera.Name, camera.DetectedCameraId ?? camera.Code,
            NotificationText.Usb2Advice, camera.CanShowInManager ? NotificationText.ShowCamera : null);
}
