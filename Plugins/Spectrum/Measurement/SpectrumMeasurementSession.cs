using Spectrum.Calibration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Spectrum;

/// <summary>Replaced on disconnect. Every published dark buffer is owned by just this connection.</summary>
internal sealed class SpectrumMeasurementSession
{
    internal const int Capacity = 2048;
    internal Guid Id { get; } = Guid.NewGuid();
    // Accessed only while the device operation gate is held.
    internal bool KeepForHost { get; set; }
    internal bool SupportsSp100 { get; set; }
    internal int Sp100ConfigurationCode { get; set; } = 1;
    internal volatile SpectrumSamples Dark = new(new float[Capacity], 0);
    private AmplitudeCalibration? amplitude;
    internal AmplitudeCalibration GetAmplitude(SpectrometerManager device) =>
        LazyInitializer.EnsureInitialized(ref amplitude, () => new AmplitudeCalibration(device, this));
}

internal sealed record SpectrumSamples(float[] Values, int SampleCount, bool HasKnownSampleCount = true,
    string Source = "None", float? IntegralTime = null, int? Average = null)
{
    internal int? KnownDarkCount => HasKnownSampleCount && Source != "None" ? SampleCount : null;

    // Legacy adaptive tables have no valid-count marker. Keep the whole buffer in that case.
    internal object Describe() => new
    {
        Source, IntegralTime, Average, SampleCount, HasKnownSampleCount,
        Sha256 = Source == "None" ? null : Convert.ToHexString(SHA256.HashData(
            MemoryMarshal.AsBytes(Values.AsSpan(0, HasKnownSampleCount ? SampleCount : Values.Length))))
    };
}
