using ColorVision.Copilot.Mcp;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotFlowRunQueryToolTests
{
    [Fact]
    public async Task CancellationReachesTheProviderAndPropagates()
    {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = Dispatcher(async (_, _, _, token) =>
        {
            entered.TrySetResult(token);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new CopilotCapabilityResult { Success = true }; }
            finally { stopped.TrySetResult(); }
        });
        using var cancellation = new CancellationTokenSource();
        var call = new CopilotListFlowRunsTool(dispatcher).ExecuteAsync(Request(), CopilotAgentToolInput.Empty, cancellation.Token);
        var providerToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(providerToken.IsCancellationRequested);
    }

    [Fact]
    public async Task InvalidInputsNeverReachEitherProvider()
    {
        var calls = 0;
        var dispatcher = Dispatcher((_, _, _, _) => { calls++; throw new InvalidOperationException("Invalid input reached provider."); });
        var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("{\"max_results\":0}")!;
        var agentArguments = arguments.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
        var agent = await new CopilotListFlowRunsTool(dispatcher).ExecuteAsync(Request(), new CopilotAgentToolInput { Arguments = agentArguments }, CancellationToken.None);
        var mcp = await dispatcher.CallAsync("list_flow_runs", arguments, CancellationToken.None);
        Assert.False(agent.Success);
        Assert.False(mcp.Success);
        Assert.Equal(CopilotToolFailureKind.Validation, agent.FailureKind);
        Assert.Equal(CopilotToolFailureKind.Validation, mcp.FailureKind);
        Assert.Equal(0, calls);
    }

    private static CopilotAgentRequest Request() => new()
    {
        Mode = CopilotAgentMode.Auto, UserText = "Inspect retained flow runs.", ConversationId = "flow-run-query", TaskId = "flow-run-query-task",
    };
    private static CopilotMcpToolDispatcher Dispatcher(Func<string?, int, string?, CancellationToken, Task<CopilotCapabilityResult>> query) => new(new CopilotMcpToolEnvironment
    {
        WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot(), FlowRunQueryProvider = query,
    });
}
