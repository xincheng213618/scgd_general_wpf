using cvColorVision;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SpectrumResources = Spectrum.Properties.Resources;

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

    internal void ReplaceAdaptiveDark(string serialNumber, SpectrumAdaptiveDarkTable? replacement, SpectrumAdaptiveDarkStore store, CancellationToken token)
    {
        // Stopping before the first exposure removes only the previous adaptive run.
        if (replacement == null) store.ClearAdaptive(serialNumber, token);
        else store.Save(serialNumber, replacement, token);
        AdaptiveDarkTable = replacement;
        AdaptiveDarkLoadFailed = false;
    }

    internal (SpectrumSamples? Dark, int Code, string? Reason) ResolveAdaptiveDark(SpectrumAdaptiveDarkTable table,
        float time, int average, int wavelengthCount, SpectrumSamples? capturedDark, bool requireAdaptive, bool singleMeasurement)
    {
        float[] values = new float[Capacity];
        int code = table.Read(time, values, out int count);
        if (code is not (0 or 1))
            return (null, code, $"自适应校零数据获取失败: {Spectrometer.GetErrorMessage(code)}");
        if (code == 1 && count == wavelengthCount)
            return (new(values, count, "Adaptive", time, average), 1, null);

        // A missing reference is usable as zero only for a manual shot outside the table's range.
        if (code == 0 && singleMeasurement && !requireAdaptive && capturedDark == null
            && MeasuredDark.KnownDarkCount == null && !MeasuredDarkLoadFailed)
            return (MeasuredDark, 1, null);

        string reason = code == 0
            ? string.Format(CultureInfo.CurrentCulture, SpectrumResources.AdaptiveAutoDarkTimeOutOfRange,
                time, table.MinimumIntegrationTimeMs, table.MaximumIntegrationTimeMs)
            : string.Format(CultureInfo.CurrentCulture, SpectrumResources.AdaptiveAutoDarkSampleCountMismatch, count, wavelengthCount);
        SpectrumSamples fallback = capturedDark ?? MeasuredDark;
        if (requireAdaptive || fallback.SampleCount == 0)
            return (null, code == 0 ? 0 : SpectrometerManager.CalibrationUnavailable, reason);
        return (fallback, 1, reason);
    }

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
