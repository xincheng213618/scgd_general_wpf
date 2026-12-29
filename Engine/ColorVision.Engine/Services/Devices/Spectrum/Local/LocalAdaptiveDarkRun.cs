using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

#if SPECTRUM_APP
namespace Spectrum.Measurement;
#else
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
namespace ColorVision.Engine.Services.Devices.Spectrum.Local;
#endif

internal enum AdaptiveDarkStage { Preparing, Sampling, Paused, Restoring, Saving }

internal readonly record struct AdaptiveDarkProgress(
    AdaptiveDarkStage Stage, int Completed, int Total, float IntegrationTimeMs,
    double EstimatedTotalMs, double RemainingMs, bool PauseRequested, bool StopRequested)
{
    internal bool IsPaused => Stage == AdaptiveDarkStage.Paused;
    internal bool CanPause => !StopRequested && (Stage is AdaptiveDarkStage.Preparing or AdaptiveDarkStage.Paused
        || Stage == AdaptiveDarkStage.Sampling && Completed + 1 < Total);
}

// Pause and stop between exposures. Interrupting a native exposure can leave the USB device busy.
internal sealed class LocalAdaptiveDarkRun(float start, int stepTime, int stepCount, int numberOfAverage)
{
#if !SPECTRUM_APP
    internal LocalAdaptiveDarkRun(SelfAdaptionInitDark settings)
        : this(settings.BeginIntegralTime, settings.StepTime, settings.StepCount, settings.NumberOfAverage) { }
#endif

    private readonly object sync = new();
    internal float BeginIntegralTime { get; } = start;
    internal int StepTime { get; } = stepTime;
    internal int StepCount { get; } = stepCount;
    internal int NumberOfAverage { get; } = numberOfAverage;
    private float integrationTimeMs = start;
    private AdaptiveDarkStage stage;
    private TaskCompletionSource? resume;
    private bool stopRequested;
    private int completed;
    private long sampleStarted;
    private double measuredMs;

    internal void TogglePause()
    {
        lock (sync)
        {
            if (resume != null) Resume();
            else if (GetProgress().CanPause) resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal void RequestStop()
    {
        lock (sync)
        {
            if (stage is AdaptiveDarkStage.Restoring or AdaptiveDarkStage.Saving) return;
            stopRequested = true;
            Resume();
        }
    }

    private void Resume()
    {
        resume?.TrySetResult();
        resume = null;
    }

    internal bool BeginSample(int count, float time, CancellationToken cancellation)
    {
        while (true)
        {
            Task wait;
            lock (sync)
            {
                FinishExposure();
                completed = count;
                integrationTimeMs = time;
                if (stopRequested) return false;
                if (resume == null)
                {
                    stage = AdaptiveDarkStage.Sampling;
                    sampleStarted = Stopwatch.GetTimestamp();
                    return true;
                }
                stage = AdaptiveDarkStage.Paused;
                wait = resume.Task;
            }
            // Device shutdown must still be able to cancel a paused operation and restore the light path.
            wait.Wait(cancellation);
        }
    }

    private void FinishExposure()
    {
        if (sampleStarted == 0) return;
        measuredMs += Stopwatch.GetElapsedTime(sampleStarted).TotalMilliseconds;
        sampleStarted = 0;
    }

    internal void BeginRestoring()
    {
        lock (sync)
        {
            // On normal completion the last row has no following BeginSample callback.
            if (sampleStarted != 0) completed++;
            FinishExposure();
            stage = AdaptiveDarkStage.Restoring;
        }
    }

    internal void BeginSaving()
    {
        lock (sync) stage = AdaptiveDarkStage.Saving;
    }

    private double ExposureMs(int count) => count * (BeginIntegralTime + (count - 1) * 0.5 * StepTime) * NumberOfAverage;

    internal AdaptiveDarkProgress GetProgress()
    {
        lock (sync)
        {
            // Integration times increase each step. Estimate readout overhead from completed exposures only.
            double elapsed = sampleStarted == 0 ? 0 : Stopwatch.GetElapsedTime(sampleStarted).TotalMilliseconds;
            double nominal = ExposureMs(completed);
            double overhead = completed == 0 ? 0 : Math.Max(0, (measuredMs - nominal) / completed);
            int total = StepCount + 1;
            double duration = ExposureMs(total) + total * overhead;
            double current = sampleStarted == 0 ? 0 : (double)integrationTimeMs * NumberOfAverage + overhead;
            double remaining = duration - nominal - completed * overhead;
            if (stage is AdaptiveDarkStage.Restoring or AdaptiveDarkStage.Saving) remaining = 0;
            else if (stopRequested) remaining = current;
            remaining = Math.Max(0, remaining - Math.Min(elapsed, current));
            return new(stage, completed, total, integrationTimeMs, duration, remaining, resume != null, stopRequested);
        }
    }
}
