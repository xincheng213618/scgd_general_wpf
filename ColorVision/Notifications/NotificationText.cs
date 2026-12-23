using System;
using System.Globalization;
using System.Resources;

namespace ColorVision.Notifications;

internal static class NotificationText
{
    private static readonly ResourceManager Resources = new(
        "ColorVision.Notifications.NotificationResources", typeof(NotificationText).Assembly);

    public static string Title => Get(nameof(Title));
    public static string TotalCount(int count) => string.Format(CultureInfo.CurrentCulture, Get(nameof(TotalCount)), count);
    public static string Unread(int count) => string.Format(CultureInfo.CurrentCulture, Get(nameof(Unread)), count);
    public static string Expiry(DateTime date) => string.Format(CultureInfo.CurrentCulture, Get(nameof(Expiry)), date);
    public static string DaysRemaining(int days) => string.Format(CultureInfo.CurrentCulture, Get(nameof(DaysRemaining)), days);
    public static string WithinOneDay => Get(nameof(WithinOneDay));
    public static string RemindAtSevenDays => Get(nameof(RemindAtSevenDays));
    public static string RemindAtOneDay => Get(nameof(RemindAtOneDay));
    public static string RemindAtExpiry => Get(nameof(RemindAtExpiry));
    public static string MuteExpired => Get(nameof(MuteExpired));
    public static string SaveFailed => Get(nameof(SaveFailed));
    public static string Dismiss => Get(nameof(Dismiss));
    public static string Details => Get(nameof(Details));
    public static string Usb2Title => Get(nameof(Usb2Title));
    public static string Usb2Advice => Get(nameof(Usb2Advice));
    public static string ShowCamera => Get(nameof(ShowCamera));
    public static string ClearAll => Get(nameof(ClearAll));
    public static string ClearAllHint => Get(nameof(ClearAllHint));
    public static string Empty => Get(nameof(Empty));

    private static string Get(string key) => Resources.GetString(key, CultureInfo.CurrentUICulture) ?? key;
}
