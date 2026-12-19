using ColorVision.Common.Utilities;
using System.Collections.Concurrent;

namespace ColorVision.UI.Tests;

public sealed class TaskConflatorTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AKeyStaysSerialUntilItsLatestPendingActionCompletesAndCanThenBeReused()
    {
        string key = Guid.NewGuid().ToString("N");
        var order = new ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskConflator.RunOrUpdate(key, async () =>
        {
            order.Enqueue("started");
            entered.SetResult();
            await release.Task;
            order.Enqueue("finished");
        });

        try
        {
            await entered.Task.WaitAsync(Watchdog);
            TaskConflator.RunOrUpdate(key, () => order.Enqueue("superseded"));
            TaskConflator.RunOrUpdate(key, () => { order.Enqueue("latest"); latest.SetResult(); });
            Assert.Equal(["started"], order);
        }
        finally
        {
            release.TrySetResult();
        }

        await latest.Task.WaitAsync(Watchdog);
        Assert.Equal(["started", "finished", "latest"], order);

        var reused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskConflator.RunOrUpdate(key, () => reused.SetResult());
        await reused.Task.WaitAsync(Watchdog);
    }
}
