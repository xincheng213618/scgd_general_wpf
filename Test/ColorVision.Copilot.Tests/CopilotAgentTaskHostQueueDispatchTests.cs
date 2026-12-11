namespace ColorVision.Copilot.Tests;

public sealed class CopilotAgentTaskHostQueueDispatchTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task CompletedTurnAutomaticallyDispatchesQueuedFollowUp()
    {
        var host = new CopilotAgentTaskHost();
        var activeStarted = NewSignal();
        var releaseActive = NewSignal();
        var secondFollowUpStarted = NewSignal();
        var executionOrder = new List<int>();
        var activeRun = host.Start(
            "conversation",
            CopilotAgentMode.Auto,
            async _ =>
            {
                activeStarted.TrySetResult();
                await releaseActive.Task;
            });
        await activeStarted.Task.WaitAsync(TestTimeout);

        Assert.True(host.TryScheduleFollowUp(
            "conversation",
            CopilotAgentMode.Auto,
            _ =>
            {
                executionOrder.Add(1);
                return Task.CompletedTask;
            },
            out var followUpRun,
            out _));
        Assert.True(host.TryScheduleFollowUp(
            "conversation",
            CopilotAgentMode.Auto,
            _ =>
            {
                executionOrder.Add(2);
                secondFollowUpStarted.TrySetResult();
                return Task.CompletedTask;
            },
            out var secondFollowUpRun,
            out _));

        releaseActive.TrySetResult();

        await secondFollowUpStarted.Task.WaitAsync(TestTimeout);
        await activeRun.Completion.WaitAsync(TestTimeout);
        await followUpRun!.Completion.WaitAsync(TestTimeout);
        await secondFollowUpRun!.Completion.WaitAsync(TestTimeout);
        Assert.True(followUpRun.HasStarted);
        Assert.Equal([1, 2], executionOrder);
    }

    [Fact]
    public async Task ReportedFailureLeavesFollowUpQueuedUntilExplicitlyStarted()
    {
        var host = new CopilotAgentTaskHost();
        var activeStarted = NewSignal();
        var releaseActive = NewSignal();
        var followUpStarted = NewSignal();
        var activeRun = host.Start(
            "conversation",
            CopilotAgentMode.Auto,
            async run =>
            {
                activeStarted.TrySetResult();
                await releaseActive.Task;
                run.SuppressAutomaticFollowUpDispatch();
            });
        await activeStarted.Task.WaitAsync(TestTimeout);

        Assert.True(host.TryScheduleFollowUp(
            "conversation",
            CopilotAgentMode.Auto,
            _ =>
            {
                followUpStarted.TrySetResult();
                return Task.CompletedTask;
            },
            out var followUpRun,
            out _));

        releaseActive.TrySetResult();
        await activeRun.Completion.WaitAsync(TestTimeout);

        Assert.False(followUpStarted.Task.IsCompleted);
        Assert.Null(host.ActiveRun);
        Assert.Equal(1, host.GetQueuePosition(followUpRun!.Id));
        Assert.True(host.TryStartQueuedRun(followUpRun.Id));
        await followUpStarted.Task.WaitAsync(TestTimeout);
        await followUpRun.Completion.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task ThrownFailureLeavesFollowUpQueued()
    {
        var host = new CopilotAgentTaskHost();
        var activeStarted = NewSignal();
        var releaseActive = NewSignal();
        var followUpStarted = NewSignal();
        var activeRun = host.Start(
            "conversation",
            CopilotAgentMode.Auto,
            async _ =>
            {
                activeStarted.TrySetResult();
                await releaseActive.Task;
                throw new InvalidOperationException("failed turn");
            });
        await activeStarted.Task.WaitAsync(TestTimeout);

        Assert.True(host.TryScheduleFollowUp(
            "conversation",
            CopilotAgentMode.Auto,
            _ =>
            {
                followUpStarted.TrySetResult();
                return Task.CompletedTask;
            },
            out var followUpRun,
            out _));

        releaseActive.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await activeRun.Completion.WaitAsync(TestTimeout));

        Assert.False(followUpStarted.Task.IsCompleted);
        Assert.Equal(1, host.GetQueuePosition(followUpRun!.Id));
        Assert.True(host.RequestCancel(followUpRun.Id));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await followUpRun.Completion.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task BlockedFollowUpDoesNotHoldIndependentConversationQueue()
    {
        var host = new CopilotAgentTaskHost();
        var activeStarted = NewSignal();
        var releaseActive = NewSignal();
        var followUpStarted = NewSignal();
        var independentStarted = NewSignal();
        var activeRun = host.Start(
            "conversation",
            CopilotAgentMode.Auto,
            async run =>
            {
                activeStarted.TrySetResult();
                await releaseActive.Task;
                run.SuppressAutomaticFollowUpDispatch();
            });
        await activeStarted.Task.WaitAsync(TestTimeout);

        Assert.True(host.TryScheduleFollowUp(
            "conversation",
            CopilotAgentMode.Auto,
            _ =>
            {
                followUpStarted.TrySetResult();
                return Task.CompletedTask;
            },
            out var followUpRun,
            out _));
        Assert.True(host.TrySchedule(
            "independent-conversation",
            CopilotAgentMode.Auto,
            _ =>
            {
                independentStarted.TrySetResult();
                return Task.CompletedTask;
            },
            out var independentRun,
            out _));

        releaseActive.TrySetResult();
        await activeRun.Completion.WaitAsync(TestTimeout);
        await independentStarted.Task.WaitAsync(TestTimeout);
        await independentRun!.Completion.WaitAsync(TestTimeout);

        Assert.False(followUpStarted.Task.IsCompleted);
        Assert.Equal(1, host.GetQueuePosition(followUpRun!.Id));
        Assert.True(host.RequestCancel(followUpRun.Id));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await followUpRun.Completion.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task ImmediateFollowUpStillStartsAfterCancellingActiveTurn()
    {
        var host = new CopilotAgentTaskHost();
        var activeStarted = NewSignal();
        var followUpStarted = NewSignal();
        var activeRun = host.Start(
            "conversation",
            CopilotAgentMode.Auto,
            async run =>
            {
                activeStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, run.CancellationToken);
            });
        await activeStarted.Task.WaitAsync(TestTimeout);

        Assert.True(host.TryScheduleFollowUpNext(
            "conversation",
            CopilotAgentMode.Auto,
            _ =>
            {
                followUpStarted.TrySetResult();
                return Task.CompletedTask;
            },
            out var followUpRun,
            out _));
        Assert.True(host.RequestCancel(activeRun.Id));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await activeRun.Completion.WaitAsync(TestTimeout));
        await followUpStarted.Task.WaitAsync(TestTimeout);
        await followUpRun!.Completion.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task QueuedCommandSuccessorRunsBeforeExistingFollowUp()
    {
        var host = new CopilotAgentTaskHost();
        var activeStarted = NewSignal();
        var releaseActive = NewSignal();
        var commandStarted = NewSignal();
        var releaseCommand = NewSignal();
        var successorStarted = NewSignal();
        var laterFollowUpStarted = NewSignal();
        var executionOrder = new List<string>();
        var activeRun = host.Start(
            "conversation",
            CopilotAgentMode.Auto,
            async _ =>
            {
                activeStarted.TrySetResult();
                await releaseActive.Task;
            });
        await activeStarted.Task.WaitAsync(TestTimeout);

        Assert.True(host.TryScheduleLocalCommandFollowUp(
            "conversation",
            CopilotAgentMode.Auto,
            async commandRun =>
            {
                executionOrder.Add("command");
                Assert.False(host.TryScheduleQueuedCommandSuccessor(
                    commandRun.Id,
                    "another-conversation",
                    CopilotAgentMode.Plan,
                    _ => Task.CompletedTask,
                    out _,
                    out var mismatchedAdmission));
                Assert.Equal(
                    CopilotRequestAdmissionReason.FollowUpConversationMismatch,
                    mismatchedAdmission.Reason);
                Assert.True(host.TryScheduleQueuedCommandSuccessor(
                    commandRun.Id,
                    "conversation",
                    CopilotAgentMode.Plan,
                    _ =>
                    {
                        executionOrder.Add("successor");
                        successorStarted.TrySetResult();
                        return Task.CompletedTask;
                    },
                    out _,
                    out var admission));
                Assert.True(admission.IsAllowed);
                // Signal only after the successor is queued; the test thread then checks QueuedCount.
                commandStarted.TrySetResult();
                await releaseCommand.Task;
            },
            runNext: false,
            out var commandRun,
            out _));
        Assert.False(commandRun!.IsAgent);
        Assert.Null(commandRun.RunControl);
        Assert.True(host.TryScheduleFollowUp(
            "conversation",
            CopilotAgentMode.Auto,
            _ =>
            {
                executionOrder.Add("later");
                laterFollowUpStarted.TrySetResult();
                return Task.CompletedTask;
            },
            out var laterFollowUpRun,
            out _));

        releaseActive.TrySetResult();
        await commandStarted.Task.WaitAsync(TestTimeout);

        Assert.False(successorStarted.Task.IsCompleted);
        Assert.Equal(2, host.QueuedCount);
        releaseCommand.TrySetResult();

        await laterFollowUpStarted.Task.WaitAsync(TestTimeout);
        await activeRun.Completion.WaitAsync(TestTimeout);
        await commandRun!.Completion.WaitAsync(TestTimeout);
        await laterFollowUpRun!.Completion.WaitAsync(TestTimeout);
        Assert.Equal(["command", "successor", "later"], executionOrder);
    }

    [Fact]
    public async Task QueuedCommandSuccessorRejectsAnOrdinaryActiveRun()
    {
        var host = new CopilotAgentTaskHost();
        var activeStarted = NewSignal();
        var releaseActive = NewSignal();
        var activeRun = host.Start(
            "conversation",
            CopilotAgentMode.Auto,
            async _ =>
            {
                activeStarted.TrySetResult();
                await releaseActive.Task;
            });

        try
        {
            await activeStarted.Task.WaitAsync(TestTimeout);

            Assert.False(host.TryScheduleQueuedCommandSuccessor(
                activeRun.Id,
                "conversation",
                CopilotAgentMode.Plan,
                _ => Task.CompletedTask,
                out var successor,
                out var admission));
            Assert.Null(successor);
            Assert.Equal(CopilotRequestAdmissionReason.NoActiveRun, admission.Reason);
        }
        finally
        {
            releaseActive.TrySetResult();
            await activeRun.Completion.WaitAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task RestoredQueueKeepsStableIdsAndDispatchesInOrderWhenWoken()
    {
        var host = new CopilotAgentTaskHost();
        var firstStarted = NewSignal();
        var releaseFirst = NewSignal();
        var secondStarted = NewSignal();
        var executionOrder = new List<int>();
        var queuedAtUtc = new DateTimeOffset(2026, 8, 10, 8, 30, 0, TimeSpan.Zero);

        Assert.True(host.TryRestoreQueuedFollowUp(
            "persisted-run-1",
            "conversation",
            CopilotAgentMode.Auto,
            queuedAtUtc,
            async _ =>
            {
                executionOrder.Add(1);
                firstStarted.TrySetResult();
                await releaseFirst.Task;
            },
            allowAutomaticDispatch: true,
            out var firstRun));
        Assert.True(host.TryRestoreQueuedFollowUp(
            "persisted-run-2",
            "conversation",
            CopilotAgentMode.Auto,
            queuedAtUtc.AddSeconds(1),
            _ =>
            {
                executionOrder.Add(2);
                secondStarted.TrySetResult();
                return Task.CompletedTask;
            },
            allowAutomaticDispatch: true,
            out var secondRun));

        Assert.Null(host.ActiveRun);
        Assert.Equal("persisted-run-1", firstRun!.Id);
        Assert.Equal(queuedAtUtc, firstRun.EnqueuedAtUtc);
        Assert.Equal(["persisted-run-1", "persisted-run-2"], host.QueuedRuns.Select(run => run.Id));
        Assert.True(host.TryStartQueuedRun(firstRun.Id));

        await firstStarted.Task.WaitAsync(TestTimeout);
        releaseFirst.TrySetResult();
        await secondStarted.Task.WaitAsync(TestTimeout);
        await firstRun.Completion.WaitAsync(TestTimeout);
        await secondRun!.Completion.WaitAsync(TestTimeout);
        Assert.Equal([1, 2], executionOrder);
    }

    [Fact]
    public async Task FailedRestoredTurnLeavesTheNextDurableItemQueued()
    {
        var host = new CopilotAgentTaskHost();
        var secondStarted = NewSignal();
        Assert.True(host.TryRestoreQueuedFollowUp(
            "persisted-run-1",
            "conversation",
            CopilotAgentMode.Auto,
            null,
            _ => throw new InvalidOperationException("failed restored turn"),
            allowAutomaticDispatch: true,
            out var firstRun));
        Assert.True(host.TryRestoreQueuedFollowUp(
            "persisted-run-2",
            "conversation",
            CopilotAgentMode.Auto,
            null,
            _ =>
            {
                secondStarted.TrySetResult();
                return Task.CompletedTask;
            },
            allowAutomaticDispatch: true,
            out var secondRun));

        Assert.True(host.TryStartQueuedRun(firstRun!.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await firstRun.Completion.WaitAsync(TestTimeout));

        Assert.False(secondStarted.Task.IsCompleted);
        Assert.Equal(1, host.GetQueuePosition(secondRun!.Id));
        Assert.True(host.RequestCancel(secondRun.Id));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await secondRun.Completion.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task FailedRestoredTurnDoesNotBlockAnIndependentConversation()
    {
        var host = new CopilotAgentTaskHost();
        var independentStarted = NewSignal();
        Assert.True(host.TryRestoreQueuedFollowUp(
            "persisted-run-1",
            "conversation",
            CopilotAgentMode.Auto,
            null,
            _ => throw new InvalidOperationException("failed restored turn"),
            allowAutomaticDispatch: true,
            out var firstRun));
        Assert.True(host.TryRestoreQueuedFollowUp(
            "persisted-run-2",
            "independent-conversation",
            CopilotAgentMode.Auto,
            null,
            _ =>
            {
                independentStarted.TrySetResult();
                return Task.CompletedTask;
            },
            allowAutomaticDispatch: true,
            out var independentRun));

        Assert.True(host.TryStartQueuedRun(firstRun!.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await firstRun.Completion.WaitAsync(TestTimeout));
        await independentStarted.Task.WaitAsync(TestTimeout);
        await independentRun!.Completion.WaitAsync(TestTimeout);
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
