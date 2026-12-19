using ColorVision.Engine.FlowProcessing;

namespace ColorVision.UI.Tests;

public sealed class FlowTemplateWorkspaceControllerTests
{

    [Fact]
    public async Task RefreshGateSerializesAndSkipsSupersededRefresh()
    {
        var gate = new FlowTemplateRefreshGate();
        long firstGeneration = gate.Advance();
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new List<string>();

        Task first = gate.ExecuteLatestAsync(
            firstGeneration,
            async isCurrent =>
            {
                firstEntered.SetResult();
                await releaseFirst.Task;
                if (isCurrent())
                    applied.Add("first");
            });
        await firstEntered.Task;
        Task untilIdle = gate.WaitUntilIdleAsync();
        Assert.False(untilIdle.IsCompleted);

        long secondGeneration = gate.Advance();
        Task second = gate.ExecuteLatestAsync(
            secondGeneration,
            isCurrent =>
            {
                if (isCurrent())
                    applied.Add("second");
                return Task.CompletedTask;
            });

        releaseFirst.SetResult();
        await Task.WhenAll(first, second, untilIdle);

        Assert.Equal(["second"], applied);
        Assert.True(gate.WaitUntilIdleAsync().IsCompletedSuccessfully);
    }

    [Fact]
    public async Task DisposingWorkspaceCompletesPendingWaiter()
    {
        var state = new FlowTemplateWorkspaceState();
        state.BeginRequest(1, 17);
        Task<FlowTemplateWorkspaceSettlement> wait =
            state.WaitForCurrentSettlementAsync();

        state.Dispose();

        FlowTemplateWorkspaceSettlement settlement = await wait;
        Assert.Equal(
            FlowTemplateWorkspaceStatus.Disposed,
            settlement.Status);
        Assert.Equal(
            FlowTemplateWorkspaceStatus.Disposed,
            (await state.WaitForCurrentSettlementAsync()).Status);
    }

    [Fact]
    public void RunLifecycleRejectsConcurrentStartAndCancelsExactRun()
    {
        var lifecycle = new FlowRunLifecycleGate();
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();

        Assert.True(lifecycle.TryBegin("SN-1", first, engineIsRunning: false));
        Assert.False(lifecycle.TryBegin("SN-2", second, engineIsRunning: false));
        Assert.True(lifecycle.CanContinue("SN-1"));
        Assert.False(lifecycle.CanContinue("SN-2"));

        Task? settlement = lifecycle.RequestCancellation();
        Assert.NotNull(settlement);
        Assert.True(first.IsCancellationRequested);
        Assert.Same(settlement, lifecycle.RequestCancellation());
        Assert.False(lifecycle.CanContinue("SN-1"));
        lifecycle.DetachCancellationSource("SN-1", first);
        lifecycle.Complete("SN-2");
        Assert.True(lifecycle.IsActive);
        Assert.False(settlement.IsCompleted);

        lifecycle.Complete("SN-1");
        Assert.True(settlement.IsCompletedSuccessfully);
        Assert.Null(lifecycle.RequestCancellation());
        Assert.False(lifecycle.IsActive);
        Assert.True(lifecycle.TryBegin("SN-2", second, engineIsRunning: false));
        Assert.False(second.IsCancellationRequested);
    }
}
