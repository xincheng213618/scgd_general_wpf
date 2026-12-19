namespace ColorVision.Copilot.Tests;

public sealed class CopilotTurnEventReducerTests
{
    [Fact]
    public void ReviewRejectsExitWithDifferentTarget()
    {
        var state = Replay(
            CopilotTurnEventState.Create(CopilotAgentMode.Review),
            [
                new CopilotTurnReviewEnteredEvent(new CopilotWorkspaceReviewTargetContext
                {
                    Target = CopilotWorkspaceReviewTarget.BaseBranch,
                    Revision = "origin/develop",
                }),
                new CopilotTurnAgentEvent(CopilotAgentEvent.Completed()),
            ]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CopilotTurnEventReducer.Reduce(
                state,
                new CopilotTurnReviewExitedEvent(new CopilotWorkspaceReviewTargetContext
                {
                    Target = CopilotWorkspaceReviewTarget.BaseBranch,
                    Revision = "origin/main",
                }, "finding", false)));

        Assert.Contains("different target", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatePersistenceBarrierWaitsForConsumerCommit()
    {
        var emitted = new List<CopilotTurnEvent>();
        var sink = new CopilotTurnEventSink(emitted.Add);

        var waitTask = sink.RequestStatePersistenceBarrierAsync(
            CancellationToken.None);

        var barrier = Assert.IsType<CopilotTurnStatePersistenceBarrierEvent>(
            Assert.Single(emitted));
        Assert.False(waitTask.IsCompleted);
        var state = CopilotTurnEventReducer.Reduce(
            CopilotTurnEventReducer.Reduce(
                CopilotTurnEventState.Create(CopilotAgentMode.Auto),
                new CopilotTurnStartedEvent(CopilotAgentMode.Auto)),
            barrier);
        Assert.True(state.Started);

        Assert.True(barrier.TryCommit());
        await waitTask;
    }

    private static CopilotTurnEventState Replay(
        CopilotTurnEventState state,
        IEnumerable<CopilotTurnEvent> trace)
    {
        if (!state.Started)
        {
            state = CopilotTurnEventReducer.Reduce(
                state,
                new CopilotTurnStartedEvent(state.TurnId, state.Mode));
        }
        foreach (var turnEvent in trace)
            state = CopilotTurnEventReducer.Reduce(state, turnEvent);
        return state;
    }
}
