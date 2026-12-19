namespace ColorVision.Copilot.Tests;

public sealed class CopilotWriteToolAdmissionTests
{
    [Fact]
    public async Task HiddenWritesAreAlsoRejectedAtTheExecutorBoundary()
    {
        var tool = new RecordingTool();
        var request = new CopilotAgentRequest
        {
            Mode = CopilotAgentMode.Diagnose,
            UserText = "Check the current application state.",
            CodexSandboxMode = CopilotCodexSandboxMode.DangerFullAccess,
        };
        Assert.Empty(new CopilotToolRegistry([tool]).FindTools(request));

        var outcome = await new CopilotToolExecutor(Array.Empty<ICopilotToolExecutionHook>()).ExecuteAsync(
            new CopilotToolInvocation
            {
                CallId = "injected-write",
                Tool = tool,
                AgentRequest = request,
                FrameworkApprovalGranted = true,
            },
            _ => { },
            CancellationToken.None);

        Assert.Equal(CopilotToolExecutionState.Denied, outcome.Execution.State);
        Assert.Equal(CopilotToolFailureKind.Authorization, outcome.Result.FailureKind);
        Assert.Equal("request_write_access_denied", outcome.Result.FailureCode);
        Assert.Equal(0, tool.ExecutionCount);
    }

    private sealed class RecordingTool : ICopilotFrameworkApprovedTool
    {
        public string Name => "RecordingWrite";
        public string Description => "Records entry into a write-capable tool body.";
        public int ExecutionCount { get; private set; }
        public CopilotToolCapabilityDescriptor Capability { get; } =
            CopilotToolCapabilityDescriptor.ProtectedWrite(CopilotToolIdempotency.NonIdempotent);
        public bool CanHandle(CopilotAgentRequest request) => true;
        public Task<CopilotToolResult> ExecuteAsync(CopilotAgentRequest request, CopilotAgentToolInput input, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            return Task.FromResult(new CopilotToolResult { ToolName = Name, Success = true, Summary = "Executed." });
        }
        public Task<CopilotToolResult> ExecuteApprovedAsync(CopilotAgentRequest request, CopilotAgentToolInput input, CancellationToken cancellationToken) =>
            ExecuteAsync(request, input, cancellationToken);
    }
}
