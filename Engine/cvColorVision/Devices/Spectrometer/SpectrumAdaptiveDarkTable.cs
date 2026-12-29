using System;
using System.Collections.Generic;
using System.Threading;

namespace cvColorVision;

/// <summary>Dark samples at a series of integration times for a spectrometer.</summary>
public sealed class SpectrumAdaptiveDarkTable
{
    internal const int MaximumSampleCount = 2048;
    private const int InvalidSamplesErrorCode = -13007;
    private readonly float[] times;
    private readonly float[][] samples;

    public delegate int CaptureSamples(float integrationTimeMs, int numberOfAverage, float[] destination, out int sampleCount);

    internal SpectrumAdaptiveDarkTable(float[] times, float[][] samples)
    {
        this.times = times;
        this.samples = samples;
    }

    /// <summary>Retained for plugin callers. Stored rows contain only valid detector samples.</summary>
    public bool HasKnownSampleCount => StoredSampleCount > 0;
    public float MinimumIntegrationTimeMs => times[0];
    public float MaximumIntegrationTimeMs => times[^1];

    internal int RowCount => times.Length;
    internal int StoredSampleCount => samples[0].Length;
    internal float GetTime(int row) => times[row];
    internal ReadOnlySpan<float> GetSamples(int row) => samples[row];

    /// <summary>Recorded integration times and valid detector samples in capture order, without interpolation.</summary>
    public IEnumerable<(float IntegrationTimeMs, ReadOnlyMemory<float> Samples)> GetRows()
    {
        for (int i = 0; i < times.Length; i++)
            yield return (times[i], samples[i]);
    }

    public static int Capture(float beginIntegralTime, int stepTime, int stepCount, int numberOfAverage,
        CaptureSamples capture, out SpectrumAdaptiveDarkTable? table, CancellationToken cancellationToken = default,
        Action<float>? progress = null)
        => CaptureCore(beginIntegralTime, stepTime, stepCount, numberOfAverage, capture, out table, cancellationToken, progress, null);

    /// <summary>Before each exposure, report the completed count and next integration time. Returning false
    /// finishes successfully with the validated rows so far, or null if none completed. Cancellation discards them.</summary>
    public static int CaptureUntilStopped(float beginIntegralTime, int stepTime, int stepCount, int numberOfAverage,
        CaptureSamples capture, out SpectrumAdaptiveDarkTable? table, CancellationToken cancellationToken, Func<int, float, bool> beginSample)
    {
        ArgumentNullException.ThrowIfNull(beginSample);
        return CaptureCore(beginIntegralTime, stepTime, stepCount, numberOfAverage, capture, out table, cancellationToken, null, beginSample);
    }

    private static int CaptureCore(float beginIntegralTime, int stepTime, int stepCount, int numberOfAverage,
        CaptureSamples capture, out SpectrumAdaptiveDarkTable? table, CancellationToken cancellationToken,
        Action<float>? progress, Func<int, float, bool>? beginSample)
    {
        ArgumentNullException.ThrowIfNull(capture);
        table = null;
        float lastTime = beginIntegralTime + (long)stepCount * stepTime;
        if (stepTime < 1 || stepCount < 1 || numberOfAverage < 1
            || !IsNativeIntegrationTime(beginIntegralTime) || !IsNativeIntegrationTime(lastTime))
            return Spectrometer.RawCaptureInvalidArgumentErrorCode;

        var times = new float[stepCount + 1];
        var samples = new float[times.Length][];
        var buffer = new float[MaximumSampleCount];
        for (int step = 0; step < times.Length; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            float time = beginIntegralTime + (long)step * stepTime;
            if (beginSample != null)
            {
                bool proceed = beginSample(step, time);
                cancellationToken.ThrowIfCancellationRequested();
                if (!proceed)
                {
                    if (step > 0) table = new SpectrumAdaptiveDarkTable(times[..step], samples[..step]);
                    return 1;
                }
            }
            progress?.Invoke(time);
            int code = capture(time, numberOfAverage, buffer, out int sampleCount);
            cancellationToken.ThrowIfCancellationRequested();
            if (code != 1)
                return code;
            if (sampleCount <= 0 || sampleCount > buffer.Length || (step > 0 && sampleCount != samples[0].Length))
                return InvalidSamplesErrorCode;
            ReadOnlySpan<float> row = buffer.AsSpan(0, sampleCount);
            foreach (float value in row)
            {
                if (!float.IsFinite(value))
                    return InvalidSamplesErrorCode;
            }

            times[step] = time;
            samples[step] = row.ToArray();
        }

        table = new SpectrumAdaptiveDarkTable(times, samples);
        return 1;
    }

    public int Read(float integrationTimeMs, float[] destination, out int sampleCount)
    {
        ArgumentNullException.ThrowIfNull(destination);
        sampleCount = 0;
        if (!float.IsFinite(integrationTimeMs) || integrationTimeMs < MinimumIntegrationTimeMs || integrationTimeMs > MaximumIntegrationTimeMs)
            return 0;
        if (destination.Length < samples[0].Length)
            return Spectrometer.RawCaptureBufferTooSmallErrorCode;

        int index = Array.BinarySearch(times, integrationTimeMs);
        if (index >= 0)
        {
            samples[index].CopyTo(destination, 0);
        }
        else
        {
            int upper = ~index;
            int lower = upper - 1;
            double offset = (double)integrationTimeMs - times[lower];
            double interval = (double)times[upper] - times[lower];
            for (int i = 0; i < samples[lower].Length; i++)
            {
                double low = samples[lower][i];
                destination[i] = (float)(low + offset * (samples[upper][i] - low) / interval);
            }
        }

        sampleCount = samples[0].Length;
        Array.Clear(destination, sampleCount, destination.Length - sampleCount);
        return 1;
    }

    internal static bool IsNativeIntegrationTime(float milliseconds)
    {
        double microseconds = milliseconds * 1000f;
        return microseconds >= 1 && microseconds <= int.MaxValue;
    }
}
