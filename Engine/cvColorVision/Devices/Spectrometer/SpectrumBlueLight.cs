using System;

namespace cvColorVision;

/// <summary>Product blue-band ratio. Uses the same sampling stride and inclusive endpoints as the Engine result table.</summary>
public static class SpectrumBlueLight
{
    public const int FixedBandVersion = 1;

    public static double CalculatePercent(ReadOnlySpan<float> samples, float start, float interval)
    {
        if (!float.IsFinite(start) || !float.IsFinite(interval) || interval <= 0) return 0;

        int stride = Math.Max(1, (int)Math.Round(1d / interval));
        double band = 0, reference = 0;
        for (int i = 0; i < samples.Length; i += stride)
        {
            float wavelength = start + i * interval;
            if (wavelength > 500) break;
            float value = samples[i];
            if (wavelength < 400 || !float.IsFinite(value) || value <= 0) continue;

            reference += value;
            if (wavelength is >= 415 and <= 455) band += value;
        }
        return reference == 0 ? 0 : Math.Round(band / reference * 100, 2);
    }
}
