using ColorVision.Copilot.Mcp;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotFlowDiagnosisTests
{
    [Fact]
    public async Task MissingSnapshotAndLogReadFailureDoNotBecomeAFlowFailureDiagnosis()
    {
        var result = await DiagnoseAsync(null, new CopilotCapabilityResult
        {
            Success = false,
            ErrorMessage = "Timeout while reading the application log",
            Content = "Unusable partial log content",
        });

        Assert.True(result.Success, result.Text);
        Assert.Contains("No active flow snapshot is available", result.Text, StringComparison.Ordinal);
        Assert.Contains("Recent log unavailable: Timeout while reading the application log", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Unusable partial log content", result.Text, StringComparison.Ordinal);
        Assert.Contains("No root cause has been established", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Timeout evidence is present", result.Text, StringComparison.Ordinal);
    }

    // A flow that fails on a device reports it only in the native SDK log; that source is kept separate and labelled.
    [Fact]
    public async Task NativeSdkLogIsSearchedWithTheSameKeywordAsASeparateSource()
    {
        var requests = new List<(string? Query, CopilotRecentLogMode Mode)>();
        var dispatcher = new CopilotMcpToolDispatcher(new CopilotMcpToolEnvironment
        {
            WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot(),
            FlowSnapshotProvider = _ => Task.FromResult<CopilotFlowContextSnapshot?>(new CopilotFlowContextSnapshot { Status = "Failed" }),
            RecentLogProvider = (query, mode, _, _, _) =>
            {
                requests.Add((query, mode));
                return Task.FromResult(new CopilotCapabilityResult
                {
                    Success = true,
                    Content = mode == CopilotRecentLogMode.NativeRecentLines ? "LOG_ERROR spectrometer not open" : "ERROR flow stopped",
                });
            },
        });

        var result = await dispatcher.CallAsync("diagnose_flow_failure", null, CancellationToken.None);

        Assert.True(result.Success, result.Text);
        Assert.Contains(("error", CopilotRecentLogMode.NativeRecentLines), requests);
        Assert.Contains("## Native SDK Log Clues", result.Text, StringComparison.Ordinal);
        Assert.Contains("LOG_ERROR spectrometer not open", result.Text, StringComparison.Ordinal);
        Assert.Contains("an earlier run is not the current failure", result.Text, StringComparison.Ordinal);
    }

    private static Task<CopilotMcpToolCallResult> DiagnoseAsync(
        CopilotFlowContextSnapshot? snapshot,
        CopilotCapabilityResult log,
        CopilotLiveContext? liveContext = null)
    {
        var dispatcher = new CopilotMcpToolDispatcher(new CopilotMcpToolEnvironment
        {
            WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot(),
            FlowSnapshotProvider = _ => Task.FromResult(snapshot),
            RecentLogProvider = (_, _, _, _, _) => Task.FromResult(log),
            LiveContextProvider = () => liveContext,
        });
        return dispatcher.CallAsync("diagnose_flow_failure", null, CancellationToken.None);
    }
}
