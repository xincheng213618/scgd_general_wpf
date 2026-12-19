namespace ColorVision.Copilot.Tests;

public sealed class CopilotConversationHistoryWindowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedBudgetFallbackPreservesTerminalEvidenceOrRejectsAnInsufficientShare(bool fitsExactly)
    {
        var marker = CopilotChatMessage.ResponseInterruptionModelMarker;
        var markerWeight = checked((int)CopilotTokenEstimator.EstimateTextWeight(marker));
        var perMessageBudget = markerWeight - (fitsExactly ? 0 : 1);
        var assistant = new CopilotChatMessage(CopilotChatRole.Assistant, new string('a', markerWeight + 40));
        assistant.MarkResponseInterrupted();
        CopilotRequestMessage[] history =
        [
            new("user", new string('g', markerWeight + 40)),
            new("user", new string('s', markerWeight + 40)) { IsSteering = true },
            new("assistant", assistant.ModelContent),
        ];
        var originalAssistantContent = history[2].Content;
        var budget = 3 * perMessageBudget;

        if (fitsExactly)
        {
            var selected = CopilotConversationHistoryWindow.SelectWithDiagnostics(history, 3, budget, budget);

            Assert.Equal(new[] { "user", "user", "assistant" }, selected.Messages.Select(message => message.Role));
            Assert.True(selected.Messages[1].IsSteering);
            Assert.Equal(marker, selected.Messages[2].Content);
            Assert.All(selected.Messages, message => Assert.True(CopilotTokenEstimator.EstimateTextWeight(message.Content) <= perMessageBudget));
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => CopilotConversationHistoryWindow.SelectWithDiagnostics(history, 3, budget, budget));
        }

        Assert.Equal(originalAssistantContent, history[2].Content);
        Assert.True(assistant.WasResponseInterrupted);
    }
}
