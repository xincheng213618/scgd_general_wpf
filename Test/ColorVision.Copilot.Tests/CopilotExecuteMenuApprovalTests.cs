using ColorVision.Copilot.Mcp;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotExecuteMenuApprovalTests
{
    private const string WorkspacePath = @"C:\ColorVision\MenuApprovalTests";
    private const long CapabilityRevision = 7;

    [Fact]
    public async Task UnapprovedInAppMenuStillPreviewsAndExecutesOnlyAfterApproval()
    {
        var query = "unapproved-menu-" + Guid.NewGuid().ToString("N");
        var calls = new List<bool>();
        var dispatcher = CreateDispatcher((_, dryRun, _) =>
        {
            calls.Add(dryRun);
            return Task.FromResult(CopilotMcpToolCallResult.Ok(dryRun ? "preview" : "scheduled"));
        });
        var request = CreateRequest(query);
        var scope = CopilotExecutionScope.ForAgentRequest(request);

        try
        {
            var result = await dispatcher.ExecuteMenuAsync(
                Arguments(query), scope, CancellationToken.None);

            Assert.True(Assert.Single(calls));
            Assert.True(result.RequiresApproval);
            Assert.True(result.ExecuteOnApproval);
            var action = Assert.Single(PendingActions(query));
            Assert.Equal(result.ApprovalActionId, action.ActionId);
            Assert.True(CopilotMcpConfirmationStore.Instance.LinkAgentCall(
                action.ActionId, "unapproved-menu-call", request, scope));

            var executed = await CopilotMcpConfirmationStore.Instance.ApproveAndExecuteAsync(
                action.ActionId,
                new CopilotConfirmationReviewContext(request.ConversationId, request.TaskId, WorkspacePath),
                CancellationToken.None);

            Assert.True(executed.Success);
            Assert.Equal(new[] { true, false }, calls);
            Assert.Equal(ConfirmableActionStatus.Executed, action.Status);
            Assert.Empty(PendingActions(query));
        }
        finally
        {
            CancelPendingActions(query);
        }
    }

    private static CopilotMcpToolDispatcher CreateDispatcher(
        Func<string, bool, CancellationToken, Task<CopilotMcpToolCallResult>> handler) => new(new CopilotMcpToolEnvironment
        {
            WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot { SolutionDirectoryPath = WorkspacePath },
            CapabilityRevisionProvider = () => CapabilityRevision,
            ExecuteMenuHandler = handler,
        });

    private static CopilotAgentRequest CreateRequest(string query) => new()
    {
        ConversationId = "menu-test-conversation",
        TaskId = "menu-test-task",
        WorkspacePath = WorkspacePath,
        UserText = query,
        Mode = CopilotAgentMode.Auto,
    };

    private static Dictionary<string, JsonElement> Arguments(string query) => new()
    {
        ["query"] = JsonSerializer.SerializeToElement(query),
        ["dry_run"] = JsonSerializer.SerializeToElement(false),
    };

    private static ConfirmableAction[] PendingActions(string query) => CopilotMcpConfirmationStore.Instance.GetPendingActions()
        .Where(action => action.Description.Contains(query, StringComparison.Ordinal))
        .ToArray();

    private static void CancelPendingActions(string query)
    {
        foreach (var action in PendingActions(query))
            CopilotMcpConfirmationStore.Instance.Cancel(action.ActionId, out _, "Menu approval test cleanup.");
    }
}
