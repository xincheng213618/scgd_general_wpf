using ColorVision.Copilot.Mcp;
using ColorVision.UI.Menus;
using ColorVision.UI.Tests;
using System.Text.Json;
using System.Windows;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotExecuteMenuApprovalTests
{
    private const string WorkspacePath = @"C:\ColorVision\MenuApprovalTests";
    private const long CapabilityRevision = 7;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InAppMenuPreviewsAndExecutesOnlyIfApprovalIsStillPending(bool cancelBeforeApproval)
    {
        const string query = nameof(ApprovalProbe);
        WpfTestHost.Invoke(() =>
        {
            var assemblies = AssemblyHandler.GetInstance();
            assemblies.UseRegisteredAssembliesOnly();
            assemblies.RegisterAssembly(typeof(ApprovalProbe).Assembly);
            ApprovalProbe.Executions = 0;
        });
        var dispatcher = new CopilotMcpToolDispatcher(new CopilotMcpToolEnvironment
        {
            WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot { SolutionDirectoryPath = WorkspacePath },
            CapabilityRevisionProvider = () => CapabilityRevision,
        });
        var request = CreateRequest(query);
        var scope = CopilotExecutionScope.ForAgentRequest(request);

        try
        {
            var result = await dispatcher.ExecuteMenuAsync(
                Arguments(query), scope, CancellationToken.None);

            Assert.Contains("execution_status: dry_run_only", result.Text);
            Assert.Equal(0, await Application.Current.Dispatcher.InvokeAsync(() => ApprovalProbe.Executions));
            Assert.True(result.RequiresApproval);
            Assert.True(result.ExecuteOnApproval);
            var action = Assert.Single(PendingActions(query));
            Assert.Equal(result.ApprovalActionId, action.ActionId);
            Assert.True(CopilotMcpConfirmationStore.Instance.LinkAgentCall(
                action.ActionId, "unapproved-menu-call", request, scope));

            if (cancelBeforeApproval)
                Assert.True(CopilotMcpConfirmationStore.Instance.Cancel(action.ActionId, out _));

            var executed = await CopilotMcpConfirmationStore.Instance.ApproveAndExecuteAsync(
                action.ActionId,
                new CopilotConfirmationReviewContext(request.ConversationId, request.TaskId, WorkspacePath),
                CancellationToken.None);

            Assert.Equal(!cancelBeforeApproval, executed.Success);
            Assert.Equal(cancelBeforeApproval ? ConfirmableActionStatus.Cancelled : ConfirmableActionStatus.Executed, action.Status);
            Assert.Equal(cancelBeforeApproval ? 0 : 1, await Application.Current.Dispatcher.InvokeAsync(() => ApprovalProbe.Executions));
            Assert.Empty(PendingActions(query));
        }
        finally
        {
            CancelPendingActions(query);
        }
    }

    public sealed class ApprovalProbe : MenuItemBase
    {
        public static int Executions { get; set; }
        public override string Header => nameof(ApprovalProbe);
        public override void Execute() => Executions++;
    }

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
