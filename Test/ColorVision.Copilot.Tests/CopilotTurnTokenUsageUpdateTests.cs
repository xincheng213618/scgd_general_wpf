namespace ColorVision.Copilot.Tests;

public sealed class CopilotTurnTokenUsageUpdateTests
{
    [Fact]
    public void ReducerRejectsUsageThatMovesBackwards()
    {
        var state = CreatePreparedChatState();
        state = CopilotTurnEventReducer.Reduce(
            state,
            new CopilotTurnTokenUsageUpdatedEvent(new CopilotTokenUsage(10, 4, 14, 3)));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CopilotTurnEventReducer.Reduce(
                state,
                new CopilotTurnTokenUsageUpdatedEvent(new CopilotTokenUsage(9, 5, 14, 3))));

        Assert.Contains("moved backwards", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReducerRejectsCompletionThatDisagreesWithLatestUsage()
    {
        var state = CreatePreparedChatState();
        state = CopilotTurnEventReducer.Reduce(
            state,
            new CopilotTurnTokenUsageUpdatedEvent(new CopilotTokenUsage(10, 2, 12)));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CopilotTurnEventReducer.Reduce(
                state,
                new CopilotTurnCompletedEvent(
                    CreateChatResult(new CopilotTokenUsage(10, 3, 13)))));

        Assert.Contains("did not match its latest update", exception.Message, StringComparison.Ordinal);
    }

    private static CopilotTurnEventState CreatePreparedChatState()
    {
        var state = CopilotTurnEventReducer.Reduce(
            CopilotTurnEventState.Create(CopilotAgentMode.Chat),
            new CopilotTurnStartedEvent(CopilotAgentMode.Chat));
        return CopilotTurnEventReducer.Reduce(
            state,
            new CopilotTurnRequestPreparedEvent(
                new CopilotPreparedTurnRequest("prepared", false)));
    }

    private static CopilotTurnResult CreateChatResult(CopilotTokenUsage usage) =>
        CopilotTurnResult.FromChat(
            usage,
            "prepared",
            chatAttachmentContextCaptured: false,
            new CopilotChatStreamResult(
                usage,
                CopilotChatFinishKind.Complete,
                "stop"));
}
