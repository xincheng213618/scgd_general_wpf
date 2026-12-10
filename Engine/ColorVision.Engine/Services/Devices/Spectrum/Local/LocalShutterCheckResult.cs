using System;

namespace ColorVision.Engine.Services.Devices.Spectrum.Local;

internal enum LocalShutterDirection { Normal, Reversed, Inconclusive }

internal sealed record LocalShutterCheckResult(float APeak, float BPeak,
    float IntegralTime, int NumberOfAverage, bool ReverseLocalShutter)
{
    internal const float FullScale = 65535f;
    public bool BothSaturated => APeak >= FullScale && BPeak >= FullScale;

    // At identical exposure the smaller peak is the blocked state. Ignore near-ties due to noise.
    public LocalShutterDirection Direction => BothSaturated || Math.Abs(APeak - BPeak) < 0.01f * FullScale
        ? LocalShutterDirection.Inconclusive
        : (APeak > BPeak) == ReverseLocalShutter ? LocalShutterDirection.Normal : LocalShutterDirection.Reversed;
}
