using System;

namespace ColorVision.Engine.Services.Devices.Spectrum;

internal static class SpectrumSyncTiming
{
    internal const double MinimumIntegralTime = 0.001;
    internal const double MaximumIntegralTime = 2_147_483.5;

    internal static (float IntegralTime, int NumberOfAverage) Calculate(float integralTime, int numberOfAverage,
        double syncFrequency, int syncFrequencyFactor)
    {
        ValidateIntegralTime(integralTime);
        if (numberOfAverage < 1)
            throw new InvalidOperationException("平均次数至少为 1。");

        double period = 1000.0 / syncFrequency;
        if (!double.IsFinite(period) || period <= 0 || syncFrequencyFactor < 1)
            throw new InvalidOperationException("同步频率和系数必须大于 0，且频率须为有限值。");

        // Match CM_Emission_GetDataSyncfreq so dark and light can share the same timing.
        float actualTime;
        int actualAverage = numberOfAverage;
        if (integralTime >= period)
        {
            actualTime = (float)(Math.Round(integralTime / period, MidpointRounding.AwayFromZero) * period);
        }
        else
        {
            double ratio = period / integralTime;
            if (ratio >= int.MaxValue)
                throw new InvalidOperationException("同步频率计算的平均次数超出范围。");
            int samplesPerPeriod = (int)ratio + 1;
            long samples = (long)samplesPerPeriod * numberOfAverage;
            if (samples > int.MaxValue / syncFrequencyFactor)
                throw new InvalidOperationException("同步频率计算的平均次数超出范围。");
            actualAverage = (int)(samples * syncFrequencyFactor);
            actualTime = (float)(period / samplesPerPeriod);
        }

        if (!IsRepresentableIntegralTime(actualTime))
            throw new InvalidOperationException("同步频率计算的积分时间超出原生微秒范围。");
        return (actualTime, actualAverage);
    }

    internal static void ValidateIntegralTime(float integralTime)
    {
        if (!IsRepresentableIntegralTime(integralTime))
            throw new InvalidOperationException($"积分时间必须在 {MinimumIntegralTime:0.###} 至 {MaximumIntegralTime:0.###} ms 范围内。");
    }

    private static bool IsRepresentableIntegralTime(float integralTime)
    {
        // The SDK multiplies single-precision milliseconds by 1000 before converting to signed int.
        double microseconds = integralTime * 1000f;
        return microseconds >= 1 && microseconds <= int.MaxValue;
    }
}
