using System;

namespace ColorVision.Engine.Services.Devices.Spectrum.Local;

internal static class SpectrumLuminousEfficacy
{
    internal static double? Calculate(double? luminousFlux, double voltage, double currentAmps)
    {
        double power = voltage * currentAmps;
        if (!double.IsFinite(power) || power == 0 || luminousFlux is not double flux) return null;
        double efficacy = flux / power;
        return double.IsFinite(efficacy) ? efficacy : null;
    }
}
