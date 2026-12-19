using ColorVision.Copilot.Mcp;
using ColorVision.Engine;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotLoadedBatchResultsToolTests
{
    [Fact]
    public async Task UnavailableRegistryKeepsItsClassificationWithoutLeakingRawExceptionText()
    {
        var dispatcher = Dispatcher(_ => throw new CopilotLoadedBatchResultsSourceUnavailableException("PRIVATE_DETAIL"));
        var agent = await new CopilotInspectLoadedBatchResultsTool(dispatcher).ExecuteAsync(Request(), CopilotAgentToolInput.Empty, CancellationToken.None);
        var mcp = await dispatcher.CallAsync("inspect_loaded_batch_results", null, CancellationToken.None);
        Assert.False(agent.Success);
        Assert.False(mcp.Success);
        Assert.Equal(CopilotToolFailureKind.NotFound, agent.FailureKind);
        Assert.Equal(agent.FailureKind, mcp.FailureKind);
        Assert.DoesNotContain("PRIVATE_DETAIL", agent.Content, StringComparison.Ordinal);
    }

    private static CopilotAgentRequest Request() => new()
    {
        Mode = CopilotAgentMode.Diagnose, UserText = "Read registered loaded batch details.", ConversationId = "loaded-batches-test", TaskId = "loaded-batches-task",
    };
    private static CopilotMcpToolDispatcher Dispatcher(Func<CancellationToken, Task<CopilotLoadedBatchResultsSnapshot>> provider) => new(new CopilotMcpToolEnvironment
    {
        WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot(), LoadedBatchResultsSnapshotProvider = provider,
    });
}
