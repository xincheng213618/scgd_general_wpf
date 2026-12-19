namespace ColorVision.Copilot.Tests;

public sealed class CopilotConversationRecencyTests
{
    [Fact]
    public void LegacyConversationMigratesUpdatedTimeIntoRecency()
    {
        var createdAt = new DateTime(2026, 8, 8, 8, 0, 0, DateTimeKind.Local);
        var updatedAt = createdAt.AddHours(2);
        var conversation = new CopilotConversationRecord
        {
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
        };

        Assert.Equal(default, conversation.RecencyAt);
        Assert.True(conversation.EnsureValid());

        Assert.Equal(updatedAt, conversation.RecencyAt);
        Assert.Equal(updatedAt, conversation.UpdatedAt);
        Assert.False(conversation.EnsureValid());
    }
}
