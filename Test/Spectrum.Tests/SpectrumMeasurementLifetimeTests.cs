using System.IO;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class SpectrumMeasurementLifetimeTests
{
    [Fact]
    public async Task NestedWindowAndUpdatePausesWaitForTheEntireMeasurementAndResumeOnce()
    {
        var lifetime = new SpectrumMeasurementLifetime();
        TaskCompletionSource<SpectrumMeasurementResult> saving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = lifetime.RunAsync(() => saving.Task);
        Assert.True(lifetime.IsActive);
        using var window = lifetime.Pause();
        using var update = lifetime.Pause();
        Assert.False(window.WhenDrained.IsCompleted);
        Assert.False(update.WhenDrained.IsCompleted);
        Assert.True((await lifetime.RunAsync(Unexpected)).IsBusy);

        saving.SetResult(new(null));
        await operation;
        await Task.WhenAll(window.WhenDrained, update.WhenDrained).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(lifetime.IsActive);
        window.Dispose();
        window.Dispose();
        Assert.True((await lifetime.RunAsync(Unexpected)).IsBusy);
        update.Dispose();
        Assert.False((await lifetime.RunAsync(() => Task.FromResult(new SpectrumMeasurementResult(null)))).IsBusy);

        static Task<SpectrumMeasurementResult> Unexpected() => throw new InvalidOperationException("Paused operation was admitted");
    }

    [Fact]
    public async Task ThrowAndCancellationDoNotKeepShutdownWaiting()
    {
        var lifetime = new SpectrumMeasurementLifetime();
        TaskCompletionSource<SpectrumMeasurementResult> failing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SpectrumMeasurementResult> cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = lifetime.RunAsync(() => failing.Task);
        var second = lifetime.RunAsync(() => cancelled.Task);
        using var pause = lifetime.Pause();
        failing.SetException(new IOException("save failed"));
        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.False(pause.WhenDrained.IsCompleted);
        cancelled.SetCanceled();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await pause.WhenDrained.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(lifetime.IsActive);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task HostedCloseRespectsExplicitBackgroundOwnerOnly(bool requestedByApi, bool exiting, bool retained)
    {
        var manager = new SpectrometerManager();
        var handle = typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.Handle))!;
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.IsConnected))!.SetValue(manager, true);
        handle.SetValue(manager, new IntPtr(123));
        var original = manager.Session;
        Assert.Equal(1, await manager.ConnectFromWindowAsync(default));
        if (requestedByApi) Assert.Equal(1, manager.Connect());
        Assert.Equal(1, await manager.ConnectFromWindowAsync(default));
        // A zero handle exercises the reset path without calling a real driver.
        handle.SetValue(manager, IntPtr.Zero);
        Assert.Equal(1, await manager.CloseWindowConnectionAsync(exiting));
        Assert.Equal(retained, manager.IsConnected);
        Assert.Equal(retained, ReferenceEquals(original, manager.Session));
        Assert.Equal(1, manager.Disconnect());
        Assert.False(manager.IsConnected);
        Assert.False(manager.Session.KeepForHost);
    }
}
