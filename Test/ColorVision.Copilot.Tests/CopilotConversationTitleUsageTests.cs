namespace ColorVision.Copilot.Tests;

public sealed class CopilotConversationTitleUsageTests
{
    [Fact]
    public async Task GeneratorPreservesUsageWhenTitleResponseIsIncomplete()
    {
        var usage = new CopilotTokenUsage(40, 6, 46);
        var generator = new CopilotConversationTitleGenerator((_, _, _) =>
            Task.FromResult(CreateReply(
                "Partial title",
                usage,
                CopilotChatFinishKind.LengthLimit)));

        var result = await generator.GenerateAsync(
            new CopilotConversationTitleRequest(CreateProfile(), "Create a title."),
            CancellationToken.None);

        Assert.Null(result.Title);
        Assert.Equal(usage, result.Usage);
    }

    private static CopilotProfileConfig CreateProfile()
    {
        return new CopilotProfileConfig
        {
            VendorType = CopilotVendorType.Custom,
            ProviderType = CopilotProviderType.OpenAICompatible,
            ApiKey = "test-key",
            BaseUrl = "https://example.test/v1",
            Model = "test-model",
            MaxTokens = 4_096,
        };
    }

    private static CopilotCompletedReplyResult CreateReply(
        string content,
        CopilotTokenUsage usage,
        CopilotChatFinishKind finishKind = CopilotChatFinishKind.Complete)
    {
        return new CopilotCompletedReplyResult(
            new CopilotChatReply(new CopilotStreamDelta(string.Empty, content), usage),
            new CopilotChatStreamResult(
                usage,
                finishKind,
                finishKind == CopilotChatFinishKind.Complete ? "stop" : "length"),
            IsContentTruncated: false);
    }

}
