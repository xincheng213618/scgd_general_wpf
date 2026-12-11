namespace ColorVision.Copilot.Tests;

public sealed class CopilotPromptHistorySearchBehaviorTests
{
    [Fact]
    public void VisibleBodyRestoresInFullWhileOnlyPreviewAndSourceAreNormalizedAndBounded()
    {
        var body = new string('x', 139) + "😀" + "\n  line two\t" + new string('y', 200);
        var title = new string('t', 79) + "😀 additional title";
        var message = new CopilotChatMessage(CopilotChatRole.User, " \n" + body + " \t")
        {
            CreatedAt = default,
            RequestContent = "hidden payload",
            IsContentDisplayOnly = true,
        };
        var conversation = CreateConversation(title, message);

        var result = Assert.Single(CopilotPromptHistorySearch.SearchAll([conversation], "line two"));

        Assert.Equal(body, result.Text);
        Assert.Equal(new string('x', 139) + "…", result.Preview);
        Assert.Equal(new string('t', 79), result.SourceSummary);
        Assert.DoesNotContain("hidden", result.Text, StringComparison.Ordinal);
        Assert.Empty(CopilotPromptHistorySearch.SearchAll([conversation], "hidden payload"));
        conversation.Title = " \t\n ";
        Assert.Equal(CopilotUiText.NewConversationTitle, Assert.Single(CopilotPromptHistorySearch.SearchAll([conversation], null)).SourceSummary);
    }

    [Fact]
    public void DeduplicationTrimsEdgesButKeepsCaseAndInternalWhitespaceDistinct()
    {
        var messages = new[] { "alpha beta", "Alpha beta", "alpha  beta", " \nalpha beta\t" }
            .Select(text => new CopilotChatMessage(CopilotChatRole.User, text));

        var results = CopilotPromptHistorySearch.Search(messages, "alpha beta");

        Assert.Equal(new[] { "Alpha beta", "alpha  beta", "alpha beta" }, results.Select(item => item.Text).Order(StringComparer.Ordinal));
        Assert.All(results, item => Assert.Equal("alpha beta", item.Preview, ignoreCase: true));
    }

    [Fact]
    public void PrefixCompletionTracksNewestMatchingUserPromptAsHistoryChanges()
    {
        const string prefix = "inspect ";
        var messages = CreateConversation("Prefix",
            new CopilotChatMessage(CopilotChatRole.User, "inspect old image"),
            new CopilotChatMessage(CopilotChatRole.User, "inspect new image"),
            new CopilotChatMessage(CopilotChatRole.User, prefix),
            new CopilotChatMessage(CopilotChatRole.Assistant, "inspect assistant result")).Messages;

        Assert.True(CopilotPromptHistoryPrefixCompletionResolver.TryResolve(messages, prefix, out var completion));
        Assert.Equal(new CopilotPromptHistoryPrefixCompletion("inspect new image", "new image"), completion);

        messages.RemoveAt(1);

        Assert.True(CopilotPromptHistoryPrefixCompletionResolver.TryResolve(messages, prefix, out completion));
        Assert.Equal(new CopilotPromptHistoryPrefixCompletion("inspect old image", "old image"), completion);
    }

    [Fact]
    public void ConversationPreviewCanMatchTermsAcrossSources()
    {
        var conversation = CreateConversation("alpha title");
        conversation.DraftText = "beta draft";
        string[] terms = ["beta", "alpha"];

        Assert.True(CopilotConversationSearchPreview.TryBuild(conversation, terms, out string preview));
        Assert.NotEmpty(preview);

        conversation.DraftText = string.Empty;
        Assert.False(CopilotConversationSearchPreview.TryBuild(conversation, terms, out _));

        conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, "alpha beta in history"));
        conversation.PreviewText = string.Empty;

        Assert.True(CopilotConversationSearchPreview.TryBuild(conversation, terms, out preview));
        Assert.Contains("alpha beta in history", preview, StringComparison.Ordinal);
    }

    private static CopilotConversationRecord CreateConversation(string title, params CopilotChatMessage[] messages)
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Title = title;
        foreach (var message in messages)
            conversation.Messages.Add(message);
        return conversation;
    }
}
