namespace ColorVision.Copilot.Tests;

public sealed class CopilotChatPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReasoningDoesNotBecomeActivityOrASearchResult(bool timeline)
    {
        var conversation = new CopilotConversationRecord();
        var message = new CopilotChatMessage(CopilotChatRole.Assistant, string.Empty);
        conversation.Messages.Add(message);
        var search = new CopilotConversationFindNavigator();
        CopilotAssistantMessagePresenter.ApplyStreamDelta(message, new CopilotStreamDelta("reasoning-only-marker", ""), timeline);

        Assert.True(message.IsThinkingInProgress);
        Assert.False(message.HasThinkingContent);
        Assert.Empty(message.ThinkingContent);
        Assert.Empty(message.LegacyThinkingContent);
        Assert.Equal(0, CopilotConversationTranscriptExpansion.Execute(conversation, "expand").EligibleMessageCount);
        search.Refresh(conversation.Messages, "reasoning-only-marker");
        Assert.Empty(search.Matches);

        CopilotAssistantMessagePresenter.ApplyStreamDelta(message, new CopilotStreamDelta("", "visible answer"), timeline);
        CopilotAssistantMessagePresenter.FinalizeMessage(message);
        Assert.Equal("visible answer", message.Content);
        Assert.False(message.IsThinkingInProgress);
        Assert.False(message.HasThinkingContent);
        Assert.Equal(timeline, message.HasResponseTimeline);
        search.Refresh(conversation.Messages, "visible answer");
        Assert.Same(message, search.Current);
    }

    [Fact]
    public void TranscriptShowsOnlyExecutionDetailsEvenWhenExpanded()
    {
        var message = new CopilotChatMessage(CopilotChatRole.Assistant, "answer")
        {
            ReasoningContent = "reasoning-only-marker",
            ExecutionContent = "Read template settings",
        };
        var conversation = new CopilotConversationRecord { Messages = [message] };
        var result = CopilotConversationTranscriptExpansion.Execute(conversation, "expand");

        Assert.Equal(1, result.ChangedMessageCount);
        Assert.True(message.IsThinkingExpanded);
        Assert.Equal(message.ExecutionContent, message.ThinkingContent);
        Assert.Equal(message.ExecutionContent, message.LegacyThinkingContent);
        var search = new CopilotConversationFindNavigator();
        search.Refresh(conversation.Messages, "reasoning-only-marker");
        Assert.Empty(search.Matches);
        search.Refresh(conversation.Messages, "template");
        Assert.Same(message, search.Current);
    }

    [Fact]
    public void LocalizedTitleDoesNotRenamePersistedOrCustomConversations()
    {
        var conversation = new CopilotConversationRecord();
        Assert.Equal(Properties.Resources.CopilotNewConversation, conversation.DisplayTitle);
        Assert.Equal(CopilotUiText.NewConversationTitle, conversation.Title);
        conversation.HasCustomTitle = true;
        Assert.Equal(conversation.Title, conversation.DisplayTitle);
    }
}
