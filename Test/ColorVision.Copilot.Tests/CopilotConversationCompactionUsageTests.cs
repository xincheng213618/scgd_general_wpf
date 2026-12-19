using Newtonsoft.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotConversationCompactionUsageTests
{
    [Fact]
    public void CompactionUsageSurvivesConversationRoundTrip()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.RecordCompactionUsage(
            new CopilotTokenUsage(64, 16, 80, 32),
            DateTimeOffset.Parse("2026-08-08T02:03:04Z"));

        var json = JsonConvert.SerializeObject(conversation);
        var restored = JsonConvert.DeserializeObject<CopilotConversationRecord>(json);

        Assert.NotNull(restored);
        Assert.Contains(nameof(CopilotConversationRecord.CompactionUsage), json, StringComparison.Ordinal);
        var usage = Assert.IsType<CopilotConversationAuxiliaryUsage>(restored.CompactionUsage);
        Assert.Equal(1, usage.RequestCount);
        Assert.Equal(new CopilotTokenUsage(64, 16, 80, 32), usage.Usage);
        Assert.Equal(DateTimeOffset.Parse("2026-08-08T02:03:04Z"), usage.LastRequestAtUtc);
    }

    [Fact]
    public void ValidationRepairsPersistedUsageAndInfersMissingRequestCount()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.CompactionUsage = new CopilotConversationAuxiliaryUsage
        {
            RequestCount = 0,
            InputTokens = 20,
            OutputTokens = 5,
            TotalTokens = 1,
            CachedInputTokens = 99,
        };

        Assert.True(conversation.EnsureValid());

        var usage = Assert.IsType<CopilotConversationAuxiliaryUsage>(conversation.CompactionUsage);
        Assert.Equal(1, usage.RequestCount);
        Assert.Equal(25, usage.TotalTokens);
        Assert.Equal(20, usage.CachedInputTokens);
        Assert.False(conversation.EnsureValid());
    }
}
