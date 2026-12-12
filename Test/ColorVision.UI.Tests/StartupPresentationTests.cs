using ColorVision.Startup;
using System.Windows;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class StartupPresentationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ProgressAdvancesWhileHostIsBusyAndWindowCancellationReleasesTheSurface()
    {
        using var close = new CancellationTokenSource();
        var host = WpfTestHost.Invoke(() => new StartupVisualHost());
        var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var ready = WpfTestHost.Invoke(() => host.StartAsync(true, "Headline", "1.2", close.Token));
            var surface = await ready.WaitAsync(Timeout);
            Assert.NotSame(host.Dispatcher, surface.Dispatcher);
            await surface.Dispatcher.InvokeAsync(() =>
            {
                Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
                Assert.True(surface.IsLoaded);
                Assert.True(surface.startupScene.IsVisible);
                surface.Unloaded += (_, _) => unloaded.TrySetResult();
                surface.Dispatcher.ShutdownFinished += (_, _) => stopped.TrySetResult();
            });

            // Hold the host dispatcher until a real timer tick on the independent surface.
            using var advanced = new ManualResetEventSlim();
            WpfTestHost.Invoke(() =>
            {
                surface.Dispatcher.InvokeAsync(() =>
                {
                    surface.startupProgressBar.ValueChanged += OnProgress;
                    surface.UpdateProgress(0, 100, 50, true, "Working");
                    void OnProgress(object sender, RoutedPropertyChangedEventArgs<double> e)
                    {
                        surface.startupProgressBar.ValueChanged -= OnProgress;
                        advanced.Set();
                    }
                });
                Assert.True(advanced.Wait(Timeout));
            });

            await surface.Dispatcher.InvokeAsync(() =>
            {
                Assert.Equal("Working", surface.startupStatusText.Text);
                Assert.InRange(surface.startupProgressBar.Value, double.Epsilon, 44);
                surface.Complete(100, "Opening");
                Assert.Equal(100, surface.startupProgressBar.Value);
                Assert.Equal("Opening", surface.startupStatusText.Text);
            });
        }
        finally { close.Cancel(); }

        await Task.WhenAll(unloaded.Task, stopped.Task).WaitAsync(Timeout);
    }

    [Fact]
    public async Task ClosingBeforeRenderDoesNotLeaveStartupWaitingForAFrame()
    {
        var canceled = new CancellationToken(canceled: true);
        var ready = WpfTestHost.Invoke(() => new StartupVisualHost().StartAsync(false, "Headline", "1.2", canceled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ready.WaitAsync(Timeout));
    }
}
