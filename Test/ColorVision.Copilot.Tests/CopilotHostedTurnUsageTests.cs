namespace ColorVision.Copilot.Tests;

public sealed class CopilotHostedTurnUsageTests
{
    private static readonly CopilotTokenUsage CurrentUsage = new(120, 30, 150, 80);

    [Fact]
    public void LegacyLastUsageStillBackfillsTheLatestCompletedAssistant()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("legacy-profile", "Legacy profile");
        var previous = new CopilotChatMessage(CopilotChatRole.Assistant, "Earlier unreported answer");
        var latest = new CopilotChatMessage(CopilotChatRole.Assistant, "Latest completed answer");
        conversation.Messages =
        [
            new CopilotChatMessage(CopilotChatRole.User, "Earlier request"), previous,
            new CopilotChatMessage(CopilotChatRole.User, "Latest request"), latest,
        ];
        conversation.SetLastUsage(CurrentUsage);

        Assert.True(conversation.EnsureValid());
        Assert.Equal(CopilotTokenUsage.Empty, previous.ReportedUsage);
        Assert.Equal(CurrentUsage, latest.ReportedUsage);
        Assert.Equal(CurrentUsage, CopilotConversationUsageDiagnostics.Capture(conversation).TotalUsage);
        Assert.False(conversation.EnsureValid());
    }
}
