using ColorVision.Copilot.Mcp;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotFlowPropertyApprovalPrivacyTests
{
    [Fact]
    public async Task ASourceRejectedSensitiveDisplayPropertyCannotPublishApprovalOrExposeTheProposedValue()
    {
        const string proposedSecret = "ordinary-proposed-credential-7319";
        var previews = 0;
        var applies = 0;
        var dispatcher = Dispatcher((request, _) =>
        {
            previews++;
            Assert.Equal("set_property", request.Operation);
            Assert.Equal("Setting", request.PropertyName);
            Assert.Equal(proposedSecret, request.Value);
            return Task.FromResult(CopilotMcpToolCallResult.Fail("flow_patch_failed", "The source refuses to read or modify this sensitive property.", CopilotToolFailureKind.Validation));
        }, (_, _) => { applies++; throw new InvalidOperationException("Rejected property must not be applied."); });
        var tool = new CopilotApplyFlowPatchTool(dispatcher);
        var input = Input("Setting", proposedSecret);
        Assert.Throws<InvalidOperationException>(() => tool.CreateApprovalPresentation(input));
        var callId = "sensitive-property-approval-" + Guid.NewGuid().ToString("N");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CopilotFrameworkApprovalCoordinator().RequestApprovalAsync(
            tool, Request(), input, callId, CancellationToken.None));

        Assert.DoesNotContain(proposedSecret, failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, previews);
        Assert.Equal(0, applies);
        Assert.DoesNotContain(CopilotMcpConfirmationStore.Instance.GetPendingActions(), action => action.AgentCallId == callId);
    }

    private static CopilotAgentToolInput Input(string propertyName, string value) => new()
    {
        Arguments = new Dictionary<string, object?>
        {
            ["operation"] = "set_property", ["expected_revision"] = new string('a', 64),
            ["node_id"] = "12345678-1234-1234-1234-123456789abc", ["property_name"] = propertyName, ["value"] = value,
        },
    };
    private static CopilotAgentRequest Request() => new()
    {
        ConversationId = "property-approval-conversation", TaskId = "property-approval-task", Mode = CopilotAgentMode.Auto,
        UserText = "Preview the exact property change before applying it.",
    };
    private static CopilotMcpToolDispatcher Dispatcher(
        Func<CopilotFlowPatchRequest, CancellationToken, Task<CopilotMcpToolCallResult>> preview,
        Func<CopilotFlowPatchRequest, CancellationToken, Task<CopilotMcpToolCallResult>> apply) =>
        new(new CopilotMcpToolEnvironment
        {
            WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot(), PreviewFlowPatchHandler = preview, ApplyFlowPatchHandler = apply,
        });
}
