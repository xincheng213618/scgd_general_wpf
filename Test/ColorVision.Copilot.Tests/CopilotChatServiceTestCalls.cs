namespace ColorVision.Copilot.Tests;

internal static class CopilotChatServiceTestCalls
{
    internal static async Task<CopilotTokenUsage> StreamReplyAsync(
        this CopilotChatService service,
        CopilotProfileConfig config,
        IReadOnlyList<CopilotRequestMessage> messages,
        Action<CopilotStreamDelta> onDelta,
        CancellationToken cancellationToken) =>
        (await service.StreamReplyAsync(config, messages, onDelta, onRetry: null, cancellationToken)).Usage;

    internal static Task<CopilotChatStreamResult> StreamReplyAsync(
        this CopilotChatService service,
        CopilotProfileConfig config,
        IReadOnlyList<CopilotRequestMessage> messages,
        Action<CopilotStreamDelta> onDelta,
        Action<CopilotProviderRetryInfo>? onRetry,
        Action<CopilotTokenUsage>? onUsageChanged,
        CancellationToken cancellationToken) =>
        service.StreamReplyCoreAsync(config, messages, onDelta, onRetry, onConnectionRecovery: null,
            onUsageChanged, requestSystemContext: null, imageAttachments: null, cancellationToken);
}
