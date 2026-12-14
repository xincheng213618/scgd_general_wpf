namespace Spectrum;

/// <summary>The device gate ends after acquisition. Shutdown must also wait for the last database write.</summary>
internal sealed class SpectrumMeasurementLifetime
{
    private readonly object gate = new();
    private int active;
    private int pauses;
    private TaskCompletionSource? drained;

    public bool IsActive => Volatile.Read(ref active) != 0;

    public async Task<SpectrumMeasurementResult> RunAsync(Func<Task<SpectrumMeasurementResult>> operation)
    {
        lock (gate)
        {
            if (pauses > 0) return new(null, ErrorMessage: "光谱测量服务正在停止", IsBusy: true);
            active++;
        }

        try { return await operation().ConfigureAwait(false); }
        finally
        {
            lock (gate)
            {
                if (--active == 0)
                {
                    drained?.TrySetResult();
                    drained = null;
                }
            }
        }
    }

    public MeasurementAdmissionPause Pause()
    {
        lock (gate)
        {
            pauses++;
            if (active != 0) drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(drained?.Task ?? Task.CompletedTask, Resume);
        }
    }

    private void Resume()
    {
        lock (gate) pauses--;
    }
}

internal sealed class MeasurementAdmissionPause(Task whenDrained, Action resume) : IDisposable
{
    private Action? release = resume;
    internal Task WhenDrained { get; } = whenDrained;
    public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
}
