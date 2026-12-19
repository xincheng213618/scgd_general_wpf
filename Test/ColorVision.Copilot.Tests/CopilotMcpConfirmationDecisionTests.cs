using ColorVision.Copilot.Mcp;
using System.Text.Json;

namespace ColorVision.Copilot.Tests
{
    public sealed class CopilotMcpConfirmationDecisionTests
    {
        private const string ConversationId = "conversation-safety-contract";
        private const string TaskId = "task-safety-contract";
        private const string WorkspacePath = @"C:\ColorVision\SafetyContract";

        [Fact]
        public async Task InAppActionExecutesImmediatelyAfterApproval()
        {
            var executionCount = 0;
            var action = CreateAction(
                executeOnApproval: true,
                executor: _ =>
                {
                    executionCount++;
                    return Task.FromResult(CopilotMcpToolCallResult.Ok("executed"));
                });

            var result = await CopilotMcpConfirmationDecision.ApproveAsync(
                CopilotMcpConfirmationStore.Instance,
                action,
                CreateReviewContext(),
                CancellationToken.None);

            Assert.True(result.Success);
            Assert.True(result.ExecutedImmediately);
            Assert.Equal(ConfirmableActionStatus.Executed, action.Status);
            Assert.Equal(1, executionCount);
        }

        [Fact]
        public void AgentFrameworkActionRequiresExactRunCapabilityCallAndSignatureScope()
        {
            var request = CreateAgentRequest();
            var agentCallId = $"call-{Guid.NewGuid():N}";
            const string executionSignature = "signature-approved";
            var approvedScope = CopilotExecutionScope.ForAgentRequest(request, runId: "run-approved")
                .WithRuntimeSnapshot("workspace-snapshot-a", capabilityRevision: 17)
                .BindToolCall("agent_tool", agentCallId, executionSignature);
            var action = CopilotMcpConfirmationStore.Instance.CreateAgentFrameworkApproval(
                "Continue the hosted task",
                "Resume after a user decision.",
                "agent_tool",
                "fields=payload",
                "{\"payload\":\"approved\"}",
                agentCallId,
                CopilotConfirmationRequestContext.ForAgent(
                    request,
                    executionScope: approvedScope),
                _ => { });

            try
            {
                Assert.True(CopilotMcpConfirmationStore.Instance.Approve(
                    action.ActionId,
                    CreateReviewContext(),
                    out _));

                var wrongRun = CopilotExecutionScope.ForAgentRequest(request, runId: "run-other")
                    .WithRuntimeSnapshot("workspace-snapshot-a", 17)
                    .BindToolCall("agent_tool", agentCallId, executionSignature);
                Assert.False(CopilotMcpConfirmationStore.Instance.BeginAgentFrameworkAction(
                    action.ActionId,
                    request,
                    WorkspacePath,
                    action.ArgumentsDigest,
                    agentCallId,
                    wrongRun));
                Assert.Equal(ConfirmableActionStatus.Approved, action.Status);

                var wrongCapability = CopilotExecutionScope.ForAgentRequest(request, runId: "run-approved")
                    .WithRuntimeSnapshot("workspace-snapshot-a", 18)
                    .BindToolCall("agent_tool", agentCallId, executionSignature);
                Assert.False(CopilotMcpConfirmationStore.Instance.BeginAgentFrameworkAction(
                    action.ActionId,
                    request,
                    WorkspacePath,
                    action.ArgumentsDigest,
                    agentCallId,
                    wrongCapability));
                Assert.Equal(ConfirmableActionStatus.Approved, action.Status);

                var wrongCall = approvedScope.BindToolCall(
                    "agent_tool",
                    $"call-{Guid.NewGuid():N}",
                    executionSignature);
                Assert.False(CopilotMcpConfirmationStore.Instance.BeginAgentFrameworkAction(
                    action.ActionId,
                    request,
                    WorkspacePath,
                    action.ArgumentsDigest,
                    agentCallId,
                    wrongCall));
                Assert.Equal(ConfirmableActionStatus.Approved, action.Status);

                var wrongSignature = approvedScope.BindToolCall(
                    "agent_tool",
                    agentCallId,
                    "signature-changed");
                Assert.False(CopilotMcpConfirmationStore.Instance.BeginAgentFrameworkAction(
                    action.ActionId,
                    request,
                    WorkspacePath,
                    action.ArgumentsDigest,
                    agentCallId,
                    wrongSignature));
                Assert.Equal(ConfirmableActionStatus.Approved, action.Status);

                Assert.True(CopilotMcpConfirmationStore.Instance.BeginAgentFrameworkAction(
                    action.ActionId,
                    request,
                    WorkspacePath,
                    action.ArgumentsDigest,
                    agentCallId,
                    approvedScope));
                Assert.Equal(ConfirmableActionStatus.Executing, action.Status);
            }
            finally
            {
                CancelIfActive(action);
            }
        }

        [Fact]
        public async Task ApprovedExternalActionRevalidatesCallerAndWorkspaceBeforeExecution()
        {
            const string callerSource = "tcp://127.0.0.1";
            var executionCount = 0;
            var action = CopilotMcpConfirmationStore.Instance.Create(
                "Apply external change",
                "Apply a protected external MCP change.",
                "confirmation-required",
                "external_change",
                "{\"value\":1}",
                _ =>
                {
                    executionCount++;
                    return Task.FromResult(CopilotMcpToolCallResult.Ok("executed"));
                },
                requestContext: new CopilotConfirmationRequestContext
                {
                    SourceKind = CopilotApprovalSourceKind.ExternalMcp,
                    RequestSource = callerSource,
                    WorkspacePath = WorkspacePath,
                    ImpactSummary = "Modifies the active workspace.",
                });
            try
            {
                Assert.True(CopilotMcpConfirmationStore.Instance.Approve(
                    action.ActionId,
                    new CopilotConfirmationReviewContext(string.Empty, string.Empty, WorkspacePath),
                    out _));

                var wrongCaller = await CopilotMcpConfirmationStore.Instance.ExecuteApprovedAsync(
                    action.ActionId,
                    action.ToolName,
                    action.ArgumentsDigest,
                    CopilotExecutionScope.ForExternalMcpSession("tcp://127.0.0.2", "tcp://127.0.0.2", WorkspacePath),
                    CancellationToken.None);
                Assert.False(wrongCaller.Success);
                Assert.Equal("action_source_mismatch", wrongCaller.ErrorCode);
                Assert.Equal(ConfirmableActionStatus.Approved, action.Status);

                var wrongWorkspace = await CopilotMcpConfirmationStore.Instance.ExecuteApprovedAsync(
                    action.ActionId,
                    action.ToolName,
                    action.ArgumentsDigest,
                    CopilotExecutionScope.ForExternalMcpSession(callerSource, callerSource, @"C:\ColorVision\OtherWorkspace"),
                    CancellationToken.None);
                Assert.False(wrongWorkspace.Success);
                Assert.Equal("action_workspace_mismatch", wrongWorkspace.ErrorCode);
                Assert.Equal(ConfirmableActionStatus.Approved, action.Status);

                var executed = await CopilotMcpConfirmationStore.Instance.ExecuteApprovedAsync(
                    action.ActionId,
                    action.ToolName,
                    action.ArgumentsDigest,
                    CopilotExecutionScope.ForExternalMcpSession(callerSource, callerSource, WorkspacePath),
                    CancellationToken.None);
                Assert.True(executed.Success);
                Assert.Equal(1, executionCount);
                Assert.Equal(ConfirmableActionStatus.Executed, action.Status);
            }
            finally
            {
                CancelIfActive(action);
            }
        }

        [Fact]
        public void AgentFrameworkApprovalSnapshotDeepFreezesMutableArguments()
        {
            var nested = new Dictionary<string, object?>
            {
                ["command"] = "approved",
            };
            var items = new List<object?>
            {
                nested,
                "stable",
            };
            var arguments = new Dictionary<string, object?>
            {
                ["payload"] = nested,
                ["items"] = items,
            };
            var mutableInput = new CopilotAgentToolInput
            {
                Query = "inspect",
                Path = @"C:\ColorVision\SafetyContract\config.json",
                Arguments = arguments,
            };

            Assert.True(CopilotAgentToolInputSnapshot.TryCreate(
                mutableInput,
                out var snapshot,
                out var error),
                error);
            var approvedBinding = CopilotAgentToolInputExactBinding.Create(snapshot);
            var approvedSignature = CopilotAgentToolInputExactBinding.CreateExecutionSignature(
                "agent_tool",
                snapshot);

            nested["command"] = "mutated";
            items.Add("late-item");
            arguments["late-field"] = true;

            Assert.Equal(approvedBinding, CopilotAgentToolInputExactBinding.Create(snapshot));
            Assert.True(CopilotAgentToolInputExactBinding.MatchesExecutionSignature(
                "agent_tool",
                snapshot,
                approvedSignature));
            Assert.False(CopilotAgentToolInputExactBinding.MatchesExecutionSignature(
                "agent_tool",
                mutableInput,
                approvedSignature));

            var frozenPayload = Assert.IsType<JsonElement>(snapshot.Arguments["payload"]);
            Assert.Equal("approved", frozenPayload.GetProperty("command").GetString());
            var frozenItems = Assert.IsType<JsonElement>(snapshot.Arguments["items"]);
            Assert.Equal(2, frozenItems.GetArrayLength());
            var writableView = Assert.IsAssignableFrom<IDictionary<string, object?>>(snapshot.Arguments);
            Assert.Throws<NotSupportedException>(() => writableView.Add("late-field", true));
        }

        private static ConfirmableAction CreateAction(
            bool executeOnApproval,
            Func<CancellationToken, Task<CopilotMcpToolCallResult>>? executor = null)
        {
            return CopilotMcpConfirmationStore.Instance.Create(
                $"Desktop pet test {Guid.NewGuid():N}",
                "Review a pending desktop pet action.",
                "confirmation-required",
                "desktop_pet_test",
                "{\"value\":1}",
                executor ?? (_ => Task.FromResult(CopilotMcpToolCallResult.Ok("executed"))),
                executeOnApproval,
                requestContext: CreateRequestContext());
        }

        private static CopilotConfirmationRequestContext CreateRequestContext() =>
            new()
            {
                SourceKind = CopilotApprovalSourceKind.InAppAgent,
                RequestSource = "in-app-agent",
                ConversationId = ConversationId,
                TaskId = TaskId,
                TaskLabel = "检查并应用桌宠模板",
                WorkspacePath = WorkspacePath,
                ImpactSummary = "将修改当前工作区的桌宠设置。",
                Reversibility = CopilotApprovalReversibility.ManualOnly,
                ReversibilitySummary = "需要手动恢复原设置。",
            };

        private static CopilotConfirmationReviewContext CreateReviewContext() =>
            new(ConversationId, TaskId, WorkspacePath);

        private static CopilotAgentRequest CreateAgentRequest() =>
            new()
            {
                ConversationId = ConversationId,
                TaskId = TaskId,
                WorkspacePath = WorkspacePath,
                UserText = "检查并应用桌宠模板",
                TaskIntentText = "检查并应用桌宠模板",
            };

        private static void CancelIfActive(ConfirmableAction action)
        {
            CopilotMcpConfirmationStore.Instance.Cancel(action.ActionId, out _);
        }
    }
}
