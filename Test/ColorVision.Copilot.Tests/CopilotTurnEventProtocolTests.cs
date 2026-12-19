namespace ColorVision.Copilot.Tests;

public sealed class CopilotTurnEventProtocolTests
{
    [Theory]
    [InlineData("different", false)]
    [InlineData("prepared", true)]
    public void RejectsChatCompletionWithDifferentPreparedRequestSnapshot(
        string resultContent,
        bool resultAttachmentContextCaptured)
    {
        var protocol = CreateStartedProtocol(CopilotAgentMode.Chat);
        protocol.Observe(new CopilotTurnRequestPreparedEvent(
            new CopilotPreparedTurnRequest("prepared", false)));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            protocol.Observe(new CopilotTurnCompletedEvent(
                CreateChatResult(resultContent, resultAttachmentContextCaptured))));

        Assert.Contains("did not match its prepared request", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAgentTurnCompletionBeforeAgentCompletedItem()
    {
        var protocol = CreateStartedProtocol(CopilotAgentMode.Auto);
        var result = CopilotTurnResult.FromAgent(
            CopilotAgentMode.Auto,
            CopilotTokenUsage.Empty,
            new CopilotAgentRunResult());
        protocol.Observe(new CopilotTurnAgentEvent(CopilotAgentEvent.AnswerDelta("partial")));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            protocol.Observe(new CopilotTurnCompletedEvent(result)));

        Assert.Contains("before its completed item", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptsFailedTerminalEventWithoutLeakingExceptionMessage()
    {
        var protocol = CreateStartedProtocol(CopilotAgentMode.Auto);
        var error = CopilotTurnError.FromException(
            new InvalidOperationException("secret-provider-detail"));
        var errorEvent = new CopilotTurnErrorEvent(
            CopilotTurnStartedEvent.DefaultTurnId,
            CopilotAgentMode.Auto,
            error);
        var terminal = CopilotTurnCompletedEvent.Failed(
            CopilotTurnStartedEvent.DefaultTurnId,
            CopilotAgentMode.Auto,
            error);

        protocol.Observe(errorEvent);
        protocol.Observe(terminal);

        Assert.Equal("turn_failed", terminal.Error?.Code);
        Assert.Same(errorEvent.Error, terminal.Error);
        Assert.DoesNotContain("secret-provider-detail", terminal.Error?.Message, StringComparison.Ordinal);
        var exception = Assert.Throws<InvalidOperationException>(protocol.RequireCompletion);
        Assert.Contains("Failed", exception.Message, StringComparison.Ordinal);
    }

    private static CopilotTurnResult CreateChatResult(
        string preparedUserMessageContent = "prepared",
        bool chatAttachmentContextCaptured = false)
    {
        return CopilotTurnResult.FromChat(
            CopilotTokenUsage.Empty,
            preparedUserMessageContent,
            chatAttachmentContextCaptured,
            new CopilotChatStreamResult(
                CopilotTokenUsage.Empty,
                CopilotChatFinishKind.Complete,
                "stop"));
    }

    private static CopilotTurnEventProtocol CreateStartedProtocol(CopilotAgentMode mode)
    {
        var protocol = new CopilotTurnEventProtocol(mode);
        protocol.Observe(new CopilotTurnStartedEvent(mode));
        return protocol;
    }
}
