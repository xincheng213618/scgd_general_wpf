using cvColorVision;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Spectrum;

/// <summary>Replaced on disconnect. Every published dark buffer is owned by just this connection.</summary>
internal sealed class SpectrumMeasurementSession
{
    internal const int Capacity = 2048;
    internal SpectrumMeasurementSession() => Dark = MeasuredDark;
    internal Guid Id { get; } = Guid.NewGuid();
    // Accessed only while the device operation gate is held.
    internal bool KeepForHost { get; set; }
    internal SpectrometerType DeviceType { get; set; }
    internal int Sp100ConfigurationCode { get; set; } = 1;
    internal SpectrumAdaptiveDarkTable? AdaptiveDarkTable { get; set; }
    internal bool AdaptiveDarkLoadFailed { get; set; }
    internal bool MeasuredDarkLoadFailed { get; set; }
    internal SpectrumSamples MeasuredDark { get; set; } = new(new float[Capacity], 0);
    // Amplitude calibration pins the last applied dark, which can be interpolated.
    internal volatile SpectrumSamples Dark;

    internal sealed record DarkTableSnapshot(Guid SessionId, string? SerialNumber, SpectrumSamples Measured,
        SpectrumAdaptiveDarkTable? Table, bool MeasuredLoadFailed, bool TableLoadFailed);

    // Capture only the two calibration sources. Dark may be an interpolation for the last measurement.
    internal DarkTableSnapshot GetDarkTable(string? serialNumber) =>
        new(Id, serialNumber, MeasuredDark, AdaptiveDarkTable, MeasuredDarkLoadFailed, AdaptiveDarkLoadFailed);

    internal void ClearDarkTable(string? serialNumber, DarkTableSnapshot expected, SpectrumAdaptiveDarkStore store)
    {
        if (GetDarkTable(serialNumber) != expected)
            throw new InvalidOperationException(DisplayText.Get("校零数据已更改，请重新打开暗表管理。"));

        if (serialNumber != null) store.Clear(serialNumber);
        Dark = MeasuredDark = new(new float[Capacity], 0);
        AdaptiveDarkTable = null;
        MeasuredDarkLoadFailed = AdaptiveDarkLoadFailed = false;
    }
}

internal sealed record SpectrumSamples(float[] Values, int SampleCount,
    string Source = "None", float? IntegralTime = null, int? Average = null)
{
    internal int? KnownDarkCount => Source != "None" ? SampleCount : null;

    internal object Describe() => new
    {
        Source, IntegralTime, Average, SampleCount, HasKnownSampleCount = true,
        Sha256 = Source == "None" ? null : Convert.ToHexString(SHA256.HashData(
            MemoryMarshal.AsBytes(Values.AsSpan(0, SampleCount))))
    };
}
