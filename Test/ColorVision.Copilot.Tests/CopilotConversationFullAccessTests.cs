using Newtonsoft.Json;
using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotConversationFullAccessTests
{
    private static readonly string Workspace = Path.GetFullPath(Path.GetTempPath());

    [Fact]
    public void WorkspaceChangeRevokesFullAccess()
    {
        var request = CreateRequest();
        request.AccessContext.PrepareUnrestrictedFullAccess(request.ConversationId, Workspace, request.TaskId);
        Assert.False(CopilotAgentAccessPolicy.CanAutoApprove(request, new CopilotShellCommandTool(), Path.Combine(Workspace, "other")));
        Assert.Equal(CopilotAgentAccessMode.ConfirmProtectedActions, request.AccessContext.Mode);
    }

    [Fact]
    public void ReopeningOrBranchingDoesNotInheritFullAccess()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        var assistant = new CopilotChatMessage(CopilotChatRole.Assistant, "Done");
        conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, "Inspect"));
        conversation.Messages.Add(assistant);
        conversation.PrepareUnrestrictedFullAccessGrant(Workspace, null);
        var restored = JsonConvert.DeserializeObject<CopilotConversationRecord>(JsonConvert.SerializeObject(conversation))!;
        Assert.Equal(CopilotAgentAccessMode.ConfirmProtectedActions, restored.AccessMode);
        Assert.Equal(CopilotAgentAccessMode.ConfirmProtectedActions, CopilotConversationBranchService.CreateBranch(conversation, assistant).AccessMode);
        Assert.Equal(CopilotAgentAccessMode.UnrestrictedFullAccess, conversation.AccessMode);
    }

    private static CopilotAgentRequest CreateRequest(CopilotAgentMode mode = CopilotAgentMode.Code) => new()
    {
        ConversationId = "full-access-conversation", TaskId = "full-access-task", WorkspacePath = Workspace,
        Mode = mode, Profile = new CopilotProfileConfig { ProviderType = CopilotProviderType.LocalCodex },
        UserText = "Run the requested command", WritableLocalRootPaths = [Workspace],
    };
}
