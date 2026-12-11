using System;

namespace ColorVision.Engine.Services.Devices.Spectrum;

// Shared by the local device and the standalone plugin. Service commands come from the device resource.
internal static class SpectrumShutterProtocol
{
    internal static string Command(bool transmitting, bool reverse) => transmitting != reverse ? "b" : "a";

    internal static string Acknowledgement(string command) => command switch
    {
        "a" => "turn on",
        "b" => "turn off",
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };

    internal static float ReadPeak(float[] samples, int count, ref int? expectedCount)
    {
        if (count <= 0 || count > samples.Length || (expectedCount.HasValue && count != expectedCount))
            throw new InvalidOperationException("原始光谱采样点数异常，无法判断快门方向。");
        expectedCount = count;
        float peak = 0;
        foreach (float value in samples.AsSpan(0, count))
        {
            if (!float.IsFinite(value)) throw new InvalidOperationException("原始光谱数据无效，无法判断快门方向。");
            peak = Math.Max(peak, value);
        }
        return peak;
    }
}

internal sealed record SpectrumShutterCheckResult(float APeak, float BPeak,
    float IntegralTime, int NumberOfAverage, bool ReverseShutter)
{
    private const float FullScale = 65535f;
    public float APercentage => APeak / FullScale * 100;
    public float BPercentage => BPeak / FullScale * 100;
    public bool BothSaturated => APeak >= FullScale && BPeak >= FullScale;

    // At the same exposure the dimmer state blocks light. Do not infer direction from noise.
    public bool? RecommendedReverse => BothSaturated || Math.Abs(APeak - BPeak) < 0.01f * FullScale
        ? null : APeak > BPeak;
    public bool? MatchesSetting => RecommendedReverse is bool reverse ? reverse == ReverseShutter : null;
}
