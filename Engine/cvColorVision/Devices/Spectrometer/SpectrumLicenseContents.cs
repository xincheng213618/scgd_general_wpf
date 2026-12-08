using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace cvColorVision;

/// <summary>Reads the metadata stored in the existing Base64 JSON device license.</summary>
public sealed record SpectrumLicenseContents(string DeviceModel, DateTimeOffset Expiry,
    string? Licensee, string? IssuingAuthority, DateTimeOffset? IssueDate)
{
    public bool IsExpired(DateTime now) => Expiry.LocalDateTime <= now;

    public static bool TryParse(string? encoded, [NotNullWhen(true)] out SpectrumLicenseContents? license)
    {
        license = null;
        if (string.IsNullOrWhiteSpace(encoded)) return false;

        try
        {
            var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
            string? deviceModel = ReadValue(payload, "device_mode");
            DateTimeOffset? expiry = ReadDate(ReadValue(payload, "expiry_date"));
            if (string.IsNullOrWhiteSpace(deviceModel) || !expiry.HasValue) return false;

            license = new SpectrumLicenseContents(deviceModel, expiry.Value, ReadValue(payload, "licensee"),
                ReadValue(payload, "issuing_authority"), ReadDate(ReadValue(payload, "issue_date")));
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    private static string? ReadValue(JObject payload, string name) =>
        payload[name] is JValue value ? value.Value<string>() : null;

    private static DateTimeOffset? ReadDate(string? value)
    {
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds)) return null;
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
