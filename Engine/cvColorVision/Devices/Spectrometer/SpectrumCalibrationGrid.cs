using System;

namespace cvColorVision;

/// <summary>The local CM_Emission_GetData calibration grid. Service and stored spectra can use different grids.</summary>
public static class SpectrumCalibrationGrid
{
    public const float Start = 380;
    public const float End = 780;
    public const double Interval = 0.1;
    public const int Count = 4001;

    public static string? ValidateRange(float start, float end)
    {
        if (!OnGrid(start) || !OnGrid(end) || end <= start)
            return "本地光谱波长须在 380–780 nm 内，按 0.1 nm 取值，且结束波长大于起始波长。";
        return null;
    }

    private static bool OnGrid(float wavelength)
    {
        if (wavelength is < Start or > End || !float.IsFinite(wavelength)) return false;
        double index = Math.Round((wavelength - (double)Start) / Interval);
        return Math.Abs(Start + index * Interval - wavelength) <= 0.0001;
    }
}
