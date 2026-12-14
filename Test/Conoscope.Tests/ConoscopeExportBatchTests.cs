using Conoscope.ApplicationServices.Export;
using Conoscope.Core;
using Conoscope.Presentation;
using OpenCvSharp;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Window = System.Windows.Window;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeExportBatchTests
{
    [Fact]
    public Task ClosingOwnerCancelsWorkAndReleasesHeadersEvenWhenTheDispatcherStopsPumping() => WithOwner(owner =>
    {
        using var entered = new ManualResetEventSlim();
        using var readAfterClose = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var source = CreateSource();
        var retained = source.Context.Channels.Y!;
        var job = new ConoscopeExportJob("test", (_, context) =>
        {
            entered.Set();
            if (!context.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            if (context.ReadXyz(0, 0).Y == 7) readAfterClose.Set();
            if (!finish.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            context.CancellationToken.ThrowIfCancellationRequested();
        });
        var result = ConoscopeExportProgressWindow.ExecuteAsync(source, [job], owner);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            owner.Close();
            Assert.True(readAfterClose.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(retained.IsDisposed);
        }
        finally { finish.Set(); }

        // Simulate the owner taking its UI pump down. Native buffers cannot depend on
        // an await continuation on that dispatcher. Drain it afterwards to check the UI path.
        bool released = SpinWait.SpinUntil(() => retained.IsDisposed, TimeSpan.FromSeconds(3));
        Drain(result);
        Assert.True(released, "Worker completed, but release of the image still required a UI dispatch.");
        Assert.Null(result.GetAwaiter().GetResult());
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ProgressWindowsOnlyRestoreTheirOwnWorkspaceAfterTheLastBatch(bool closeOwner) => WithOwner(owner =>
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var a = Dialog(first);
        var b = Dialog(second);
        var aClosed = a.ShowProgressAsync(owner);
        var bClosed = b.ShowProgressAsync(owner);
        Assert.False(owner.IsEnabled);
        Assert.True(a.IsEnabled && b.IsEnabled);
        if (closeOwner)
        {
            owner.Close();
            Drain(Task.WhenAll(aClosed, bClosed));
            Assert.True(first.IsCancellationRequested && second.IsCancellationRequested);
        }
        else
        {
            a.Finish(new(1, null));
            Drain(aClosed);
            Assert.False(owner.IsEnabled);
            b.Close();
            Assert.True(second.IsCancellationRequested);
            Assert.False(bClosed.IsCompleted);
            b.Finish(new(0, null));
            Assert.True(b.IsVisible);
            b.Close();
            Drain(bClosed);
            Assert.True(owner.IsEnabled);
        }

        static ConoscopeExportProgressWindow Dialog(CancellationTokenSource token) =>
            new([new("test", (_, _) => { })], token) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
    });

    private static void Drain(Task task)
    {
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            var timeout = task.WaitAsync(TimeSpan.FromSeconds(5));
            timeout.GetAwaiter().OnCompleted(() => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }
        Assert.True(task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static Task WithOwner(Action<Window> check) => ConoscopeSta.Run(() =>
    {
        var previous = SynchronizationContext.Current;
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var owner = new Window
        {
            ShowInTaskbar = false, Opacity = 0, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, Width = 40, Height = 40
        };
        try
        {
            owner.Show();
            check(owner);
        }
        finally
        {
            if (owner.IsVisible) owner.Close();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    });

    [Fact]
    public async Task PreCancelledBatchNeverOpensAFileButStillReleasesItsBuffers()
    {
        var source = CreateSource();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var result = await ConoscopeExportBatch.RunAsync(source,
            [new("unreachable", (_, _) => throw new InvalidOperationException())], cancel.Token,
            new ImmediateProgress(_ => throw new InvalidOperationException()));

        Assert.Equal(new ConoscopeBatchResult(0, null), result);
        Assert.True(source.Context.Channels.Y!.IsDisposed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OnlyReplacedFilesAreCountedAndTheBatchStopsOnTheFirstFailure(bool cancelSecond, bool lockSecond)
    {
        using var cancel = new CancellationTokenSource();
        var source = CreateSource();
        List<ConoscopeBatchProgress> reports = [];
        string[] paths = [Path.GetTempFileName(), Path.GetTempFileName(), Path.GetTempFileName()];
        try
        {
            foreach (var path in paths) File.WriteAllText(path, "previous");
            var jobs = paths.Select(path => new ConoscopeExportJob(path,
                (file, data) => ConoscopeExportService.ExportAngleModeToCsv(file, ExportChannel.Y, data))).ToArray();
            ConoscopeBatchResult result;
            using (var fileLock = lockSecond ? File.Open(paths[1], FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                result = await ConoscopeExportBatch.RunAsync(source, jobs, cancel.Token, new ImmediateProgress(update =>
                {
                    reports.Add(update);
                    if (cancelSecond && update is { FileIndex: 1, Samples: not null }) cancel.Cancel();
                }));
            }

            bool interrupted = cancelSecond || lockSecond;
            Assert.Equal(interrupted ? 1 : 3, result.CompletedFiles);
            if (lockSecond) Assert.True(result.Error is IOException or UnauthorizedAccessException);
            else Assert.Null(result.Error);
            Assert.True(source.Context.Channels.Y!.IsDisposed);
            Assert.Equal(interrupted ? new[] { 0, 1 } : [0, 1, 2], reports.Where(p => p.Samples == null).Select(p => p.FileIndex));
            Assert.Equal(new ConoscopeExportProgress(180 * 121, 180 * 121), reports.Last(p => p.FileIndex == 0).Samples);
            for (int i = 0; i < paths.Length; i++)
            {
                Assert.Equal(i >= result.CompletedFiles, File.ReadAllText(paths[i]) == "previous");
                Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(paths[i])!, $".{Path.GetFileName(paths[i])}.*.tmp"));
            }
        }
        finally
        {
            foreach (var path in paths) File.Delete(path);
        }
    }

    private sealed class ImmediateProgress(Action<ConoscopeBatchProgress> report) : IProgress<ConoscopeBatchProgress>
    {
        public void Report(ConoscopeBatchProgress value) => report(value);
    }

    private static ConoscopeExportSource CreateSource()
    {
        using Mat y = new(2, 2, MatType.CV_32FC1, Scalar.All(7));
        return new(new("VA60", new(1, 1), 60, 1), new(null, y, null));
    }
}
