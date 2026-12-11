namespace ColorVision.Copilot.Tests;

public sealed class CopilotTurnSteeringLifecycleTests
{

    [Fact]
    public void ReducerAcceptsDistinctDeliveredAndRecoveredMessages()
    {
        var delivery = CopilotAgentEvent.SteeringDelivered(
        [
            new CopilotSteeringMessageSnapshot("message:1", "use the current file"),
        ]);
        var recovery = CopilotAgentEvent.SteeringRecovery(
        [
            new CopilotSteeringMessageSnapshot("message:2", "also run the focused tests"),
        ]);
        var state = Observe(CreateStartedState(), delivery);
        state = Observe(state, recovery);

        var duplicateDelivery = Assert.Throws<InvalidOperationException>(() => Observe(state, delivery));
        Assert.Contains("as delivered more than once", duplicateDelivery.Message, StringComparison.Ordinal);
        var duplicateRecovery = Assert.Throws<InvalidOperationException>(() => Observe(state, recovery));
        Assert.Contains("as recovered more than once", duplicateRecovery.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReducerRejectsDeliveredMessageThatIsLaterRecovered()
    {
        var state = Observe(
            CreateStartedState(),
            CopilotAgentEvent.SteeringDelivered(
            [
                new CopilotSteeringMessageSnapshot("message:1", "continue"),
            ]));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Observe(
                state,
                CopilotAgentEvent.SteeringRecovery(
                [
                    new CopilotSteeringMessageSnapshot("message:1", "continue"),
                ])));

        Assert.Contains("both delivered and recovered", exception.Message, StringComparison.Ordinal);
    }

    private static CopilotTurnEventState CreateStartedState() =>
        CopilotTurnEventReducer.Reduce(
            CopilotTurnEventState.Create(CopilotAgentMode.Auto),
            new CopilotTurnStartedEvent(CopilotAgentMode.Auto));

    private static CopilotTurnEventState Observe(
        CopilotTurnEventState state,
        CopilotAgentEvent agentEvent) =>
        CopilotTurnEventReducer.Reduce(state, new CopilotTurnAgentEvent(agentEvent));
}
