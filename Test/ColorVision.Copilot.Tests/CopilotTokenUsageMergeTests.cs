using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotTokenUsageMergeTests
{
    [Fact]
    public void ProgressSaturatesMergedPartsWithoutOverflow()
    {
        var previous = new CopilotTokenUsage(int.MaxValue - 10, 5, int.MaxValue - 5, 100);

        var merged = previous.MergeProgress(new CopilotTokenUsage(int.MaxValue, 20, 0, 90));

        Assert.Equal(int.MaxValue, merged.InputTokens);
        Assert.Equal(20, merged.OutputTokens);
        Assert.Equal(int.MaxValue, merged.TotalTokens);
        Assert.Equal(int.MaxValue, merged.EffectiveTotalTokens);
        Assert.Equal(100, merged.CachedInputTokens);
    }

    [Fact]
    public async Task PartialFrameworkUsageCannotReopenAnExhaustedProviderBudget()
    {
        var provider = new PartialUsageChatClient();
        using var client = new CopilotTokenBudgetChatClient(provider, new CopilotAgentTokenBudget
        {
            ContextWindowTokens = CopilotAgentTokenBudget.MinimumContextWindowTokens,
            MaxOutputTokens = 128,
            RequestTokenBudget = 4_096,
        });
        var messages = new[] { new ChatMessage(ChatRole.User, "Continue the task.") };
        var updateCount = 0;

        await foreach (var update in client.GetStreamingResponseAsync(messages))
        {
            Assert.Single(update.Contents.OfType<UsageContent>());
            updateCount++;
        }

        var snapshot = client.Snapshot;
        Assert.Equal(2, updateCount);
        Assert.Equal(1_000, snapshot.ReportedInputTokens);
        Assert.Equal(600, snapshot.ReportedOutputTokens);
        Assert.Equal(5_000, snapshot.ReportedTotalTokens);
        Assert.Equal(5_000, snapshot.ConsumedTokens);
        Assert.True(snapshot.BudgetExhausted);
        Assert.False(snapshot.UsedEstimatedUsage);
        await Assert.ThrowsAsync<CopilotAgentTokenBudgetExceededException>(() =>
            client.GetResponseAsync(messages));
        Assert.Equal(1, provider.CallCount);
        Assert.Equal(1, client.Snapshot.ProviderCalls);
    }

    private sealed class PartialUsageChatClient : IChatClient
    {
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Unexpected extra call.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CallCount++;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new UsageContent(new UsageDetails
                {
                    InputTokenCount = 1_000,
                    OutputTokenCount = 500,
                    TotalTokenCount = 5_000,
                })],
            };
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new UsageContent(new UsageDetails
                {
                    InputTokenCount = 1_000,
                    OutputTokenCount = 600,
                })],
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
