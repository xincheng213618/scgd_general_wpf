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

    private static CopilotConversationRecord CreateConversation(string title, params CopilotChatMessage[] messages)
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Title = title;
        foreach (var message in messages)
            conversation.Messages.Add(message);
        return conversation;
    }
}
