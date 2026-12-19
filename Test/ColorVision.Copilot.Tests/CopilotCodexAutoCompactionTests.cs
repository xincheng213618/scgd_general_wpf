namespace ColorVision.Copilot.Tests;

public sealed class CopilotCodexAutoCompactionTests
{
    [Fact]
    public void AutomaticCompactionRemeasuresChangedMessagesAfterAnEarlierUiMeasurement()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, "Short request"));
        var response = new CopilotChatMessage(CopilotChatRole.Assistant, "Short answer");
        conversation.Messages.Add(response);
        var limits = new CopilotConversationHistoryLimits(64, 100_000, 50_000);
        var history = CopilotConversationCompactionContext.Build(conversation, null, useModelContent: true);
        var earlierUsage = CopilotConversationAutoCompactionPolicy.MeasureHistory(history, limits, "", 0);
        var options = new CopilotConversationAutoCompactionOptions(true, 85, 200, CopilotModelAutoCompactTokenLimitScope.Total);
        Assert.False(CopilotConversationAutoCompactionPolicy.Evaluate(conversation, limits, "", options).ShouldCompact);

        response.Content = new string('中', 300);
        var current = CopilotConversationAutoCompactionPolicy.Evaluate(conversation, limits, "", options);

        Assert.True(current.ShouldCompact);
        Assert.Equal(CopilotConversationAutoCompactionTrigger.ConfiguredTokenLimit, current.Trigger);
        Assert.True(current.ActiveWeight > earlierUsage.ActiveWeight);
        Assert.Equal("Short answer", history[1].Content);
    }

    [Fact]
    public void BodyAfterPrefixExcludesTheCarriedCompactionSummaryFromTheTokenThreshold()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, "First request"));
        var boundary = new CopilotChatMessage(CopilotChatRole.Assistant, "First response");
        conversation.Messages.Add(boundary);
        conversation.Compaction = new CopilotConversationCompaction
        {
            StrategyVersion = CopilotConversationCompaction.CurrentStrategyVersion,
            Summary = new string('s', 2_000),
            ThroughMessageId = boundary.Id,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            SourceMessageCount = 2,
            SourceCharacters = 2_100,
        };
        conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, new string('u', 80)));
        conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.Assistant, new string('a', 80)));
        var limits = new CopilotConversationHistoryLimits(64, 100_000, 50_000);

        var total = CopilotConversationAutoCompactionPolicy.Evaluate(
            conversation,
            limits,
            pendingPrompt: "continue",
            new CopilotConversationAutoCompactionOptions(
                Enabled: true,
                ThresholdPercent: 85,
                ModelTokenLimit: 200,
                ModelTokenLimitScope: CopilotModelAutoCompactTokenLimitScope.Total));
        var body = CopilotConversationAutoCompactionPolicy.Evaluate(
            conversation,
            limits,
            pendingPrompt: "continue",
            new CopilotConversationAutoCompactionOptions(
                Enabled: true,
                ThresholdPercent: 85,
                ModelTokenLimit: 200,
                ModelTokenLimitScope: CopilotModelAutoCompactTokenLimitScope.BodyAfterPrefix));
        var usage = CopilotConversationAutoCompactionPolicy.Measure(conversation, limits, "continue");

        Assert.True(total.ShouldCompact);
        Assert.Equal(CopilotConversationAutoCompactionTrigger.ConfiguredTokenLimit, total.Trigger);
        Assert.True(total.EvaluatedTokens >= total.ThresholdTokens);
        Assert.False(body.ShouldCompact);
        Assert.True(body.EvaluatedTokens < body.ThresholdTokens);
        Assert.True(usage.CarriedPrefixWeight > 0);
        Assert.Equal(usage.ActiveWeight, usage.CarriedPrefixWeight + usage.BodyAfterPrefixWeight);
    }
}
