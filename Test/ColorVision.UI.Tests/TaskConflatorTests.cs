using ColorVision.Common.Utilities;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;

namespace ColorVision.UI.Tests;

public sealed class TaskConflatorTests
{
    private static readonly IDictionary Executors = (IDictionary)typeof(TaskConflator)
        .GetField("_executors", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task FinishedAndFaultedActionsReleaseTheirKeys()
    {
        string finished = Guid.NewGuid().ToString("N");
        string faulted = Guid.NewGuid().ToString("N");
        var finishedAction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultedAction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskConflator.RunOrUpdate(finished, () => finishedAction.SetResult());
        TaskConflator.RunOrUpdate(faulted, () =>
        {
            faultedAction.SetResult();
            throw new InvalidOperationException("injected failure");
        });

        await Task.WhenAll(finishedAction.Task, faultedAction.Task).WaitAsync(Watchdog);
        Assert.True(SpinWait.SpinUntil(() => !Executors.Contains(finished) && !Executors.Contains(faulted), Watchdog));
    }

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
        Assert.True(SpinWait.SpinUntil(() => !Executors.Contains(key), Watchdog));

        var reused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskConflator.RunOrUpdate(key, () => reused.SetResult());
        await reused.Task.WaitAsync(Watchdog);
    }
}
