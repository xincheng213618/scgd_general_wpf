namespace ColorVision.Copilot.Tests;

public sealed class CopilotToolExecutionAuditLoggerTests
{
    [Fact]
    public void RecordKeepsRawSessionTokenArgumentsAndWorkspacePathOutOfScopeProjection()
    {
        CopilotSharedStateFixture.ResetAuditLog(typeof(CopilotToolExecutionAuditLogger));
        try
        {
            const string rawSessionToken = "raw-session-token-that-must-not-be-audited";
            const string rawArgument = "raw-argument-that-must-not-be-audited";
            const string rawWorkspacePath = @"C:\Customers\SensitiveWorkspace";
            var input = new CopilotAgentToolInput
            {
                Arguments = new Dictionary<string, object?>
                {
                    ["api_token"] = rawArgument,
                },
            };
            var signature = CopilotAgentToolInputExactBinding.CreateExecutionSignature("test_tool", input);
            var scope = CopilotExecutionScope.ForExternalMcpSession(
                    rawSessionToken,
                    "test-caller",
                    rawWorkspacePath)
                .BindToolCall("test_tool", "provider-call-8", signature);

            Record(scope, "provider-call-8");

            var entry = Assert.Single(CopilotToolExecutionAuditLogger.GetRecentEntries());
            Assert.Equal(scope.SessionIdentity, entry.SessionIdentity);
            Assert.Equal(scope.CallerIdentity, entry.CallerIdentity);
            Assert.Equal(scope.WorkspaceIdentity, entry.WorkspaceIdentity);
            Assert.Equal(signature, entry.ArgumentsSignature);
            Assert.DoesNotContain(rawSessionToken, entry.SessionIdentity, StringComparison.Ordinal);
            Assert.DoesNotContain(rawArgument, entry.ArgumentsSignature, StringComparison.Ordinal);
            Assert.DoesNotContain(rawWorkspacePath, entry.WorkspaceIdentity, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(rawSessionToken, string.Join('|',
                entry.ScopeId,
                entry.AuthorizationScopeId,
                entry.OperationBindingId,
                entry.TraceId,
                entry.SessionIdentity,
                entry.WorkspaceIdentity,
                entry.ProviderCallId,
                entry.ArgumentsSignature), StringComparison.Ordinal);
        }
        finally
        {
            CopilotSharedStateFixture.ResetAuditLog(typeof(CopilotToolExecutionAuditLogger));
        }
    }

    private static void Record(
        CopilotExecutionScope scope,
        string callId,
        CopilotAgentRequest? request = null)
    {
        CopilotToolExecutionAuditLogger.Record(new CopilotToolExecutionOutcome
        {
            Invocation = new CopilotToolInvocation
            {
                ExecutionScope = scope,
                AgentRequest = request!,
            },
            Result = new CopilotToolResult
            {
                Success = true,
            },
            Execution = new CopilotToolExecutionInfo
            {
                CallId = callId,
                RuntimeName = "test",
                ToolName = "test_tool",
                State = CopilotToolExecutionState.Completed,
                StartedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                ArgumentSummary = "fields=api_token",
            },
        });
    }
}
