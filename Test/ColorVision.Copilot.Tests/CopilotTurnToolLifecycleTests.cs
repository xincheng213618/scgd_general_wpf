namespace ColorVision.Copilot.Tests;

public sealed class CopilotTurnToolLifecycleTests
{
    private const string TurnId = "run:11111111111111111111111111111111";

    [Fact]
    public void ReducerRejectsAgentCompletionWhileToolIsRunning()
    {
        var state = Observe(
            CreateStartedState(),
            CopilotAgentEvent.ToolStarted(CreateExecution(CopilotToolExecutionState.Running)));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Observe(state, CopilotAgentEvent.Completed()));

        Assert.Contains("tool item was still active", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReducerRejectsResultThatChangesExecutionIdentity()
    {
        var state = Observe(
            CreateStartedState(),
            CopilotAgentEvent.ToolStarted(CreateExecution(CopilotToolExecutionState.Running)));
        var mismatched = CreateExecution(
            CopilotToolExecutionState.Completed,
            durationMs: 10,
            runtimeName: "different-runtime");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Observe(state, CreateTerminalResult(mismatched, success: true)));

        Assert.Contains("did not match", exception.Message, StringComparison.Ordinal);
    }

    private static CopilotTurnEventState CreateStartedState() =>
        CopilotTurnEventReducer.Reduce(
            CopilotTurnEventState.Create(CopilotAgentMode.Auto, TurnId),
            new CopilotTurnStartedEvent(TurnId, CopilotAgentMode.Auto));

    private static CopilotTurnEventState Observe(
        CopilotTurnEventState state,
        CopilotAgentEvent agentEvent) =>
        CopilotTurnEventReducer.Reduce(state, new CopilotTurnAgentEvent(agentEvent));

    private static CopilotAgentEvent CreateTerminalResult(
        CopilotToolExecutionInfo execution,
        bool success) =>
        CopilotAgentEvent.FromToolResult(
            new CopilotToolResult
            {
                ToolName = execution.ToolName,
                Success = success,
                Summary = success ? "Protected tool completed." : "Protected tool was rejected.",
                FailureKind = success
                    ? CopilotToolFailureKind.None
                    : CopilotToolFailureKind.Validation,
            },
            execution);

    private static CopilotToolExecutionInfo CreateExecution(
        CopilotToolExecutionState state,
        long durationMs = 0,
        long queueDurationMs = 0,
        string runtimeName = "agent-framework") => new()
        {
            CallId = "provider-call-1",
            Round = 1,
            Attempt = 1,
            MaxAttempts = 2,
            RuntimeName = runtimeName,
            ToolName = "ProtectedTool",
            Access = CopilotToolAccess.Write,
            RiskLevel = CopilotToolRiskLevel.High,
            ApprovalMode = CopilotToolApprovalMode.Always,
            Idempotency = CopilotToolIdempotency.NonIdempotent,
            ConcurrencyMode = CopilotToolConcurrencyMode.Exclusive,
            ConcurrencyKey = "resource:test",
            ArgumentSummary = "path=C:\\workspace\\file.txt",
            State = state,
            FailureKind = state == CopilotToolExecutionState.Failed
                ? CopilotToolFailureKind.Validation
                : CopilotToolFailureKind.None,
            StartedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1),
            CompletedAtUtc = state is not (CopilotToolExecutionState.Pending
                or CopilotToolExecutionState.Running
                or CopilotToolExecutionState.AwaitingApproval)
                    ? DateTimeOffset.UtcNow
                    : null,
            DurationMs = durationMs,
            QueueDurationMs = queueDurationMs,
            TimeoutMs = 30_000,
        };
}
