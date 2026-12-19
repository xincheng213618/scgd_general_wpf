namespace ColorVision.Copilot.Tests;

public sealed class CopilotComposerSessionTests
{
    [Fact]
    public void LoadingAnotherConversationInvalidatesAnOldTokenEvenAfterSwitchingBack()
    {
        var first = CreateConversation("first", "first draft");
        var second = CreateConversation("second", "second draft");
        var session = new CopilotComposerSession();
        session.Load(first);
        var firstCapture = session.Capture();

        session.Load(second);
        session.Load(first);
        var reloadedVersion = session.Version;

        Assert.False(session.CommitScheduled(firstCapture.Token));
        Assert.Equal("first draft", session.Text);
        Assert.Equal(reloadedVersion, session.Version);
        Assert.NotEqual(firstCapture.Version, session.Version);
    }

    private static CopilotConversationRecord CreateConversation(
        string id,
        string text,
        CopilotAgentMode requestMode = CopilotAgentMode.Auto,
        CopilotWorkspaceReviewTargetContext? workspaceReviewTarget = null)
    {
        var conversation = CopilotConversationRecord.CreateEmpty(string.Empty, string.Empty);
        conversation.Id = id;
        conversation.DraftText = text;
        conversation.DraftRequestMode = requestMode;
        conversation.DraftWorkspaceReviewTarget = workspaceReviewTarget;
        return conversation;
    }
}
