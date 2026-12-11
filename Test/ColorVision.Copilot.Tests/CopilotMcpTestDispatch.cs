using ColorVision.Copilot.Mcp;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

internal static class CopilotMcpTestDispatch
{
    internal static Task<CopilotMcpToolCallResult> CallAsync(
        this CopilotMcpToolDispatcher dispatcher,
        string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken cancellationToken) =>
        dispatcher.CallExternalAsync(toolName, arguments,
            CopilotExecutionScope.ForInProcess("in-process-external"), cancellationToken);

    internal static Task<CopilotMcpToolCallResult> CallExternalAsync(
        this CopilotMcpToolDispatcher dispatcher,
        string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        string callerSource,
        CancellationToken cancellationToken) =>
        dispatcher.CallExternalAsync(toolName, arguments,
            CopilotExecutionScope.ForExternalMcpSession(callerSource, callerSource), cancellationToken);
}
