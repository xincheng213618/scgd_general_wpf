using ColorVision.Copilot.Mcp;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotFlowDisconnectionToolTests
{
    private const string Revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SourceNode = "12345678-1234-1234-1234-123456789abc";
    private const string TargetNode = "87654321-4321-4321-4321-cba987654321";
    private const string Workspace = @"C:\ColorVision\DisconnectionToolTests";

    [Fact]
    public async Task ExternalConfirmationBindsTheFrozenTupleDigestAndCallerBeforeApplyingOnce()
    {
        using var session = new Session();
        var arguments = Arguments();
        var preview = await session.Call("preview_flow_patch", arguments);
        Assert.True(preview.Success, preview.Text);
        Assert.False(preview.RequiresApproval);
        Assert.Empty(session.ApplyRequests);
        var pending = await session.Call("apply_flow_patch", arguments);
        var action = session.Action(pending);
        var reviewed = session.PreviewRequests.Last();
        Assert.True(pending.RequiresApproval);
        Assert.False(pending.ExecuteOnApproval);
        Assert.Contains("断开", action.Description, StringComparison.Ordinal);
        Assert.Equal(Digest(arguments), action.ArgumentsDigest);
        Assert.Equal(CopilotApprovalReviewTextEncoder.Encode(session.PreviewText), action.ReviewDetails);
        arguments["source_port_id"] = JsonSerializer.SerializeToElement("out:9");
        Assert.True(CopilotMcpConfirmationStore.Instance.Approve(action.ActionId, ReviewContext(), out _));

        var tampered = await session.Call("confirm_action", Confirm(action, Digest(arguments)));
        Assert.False(tampered.Success);
        Assert.Equal("action_arguments_mismatch", tampered.ErrorCode);
        var foreign = await session.Dispatcher.CallExternalAsync("confirm_action", Confirm(action, action.ArgumentsDigest),
            "different-disconnection-caller-" + Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.False(foreign.Success);
        Assert.Equal("action_source_mismatch", foreign.ErrorCode);
        Assert.Empty(session.ApplyRequests);

        var result = await session.Call("confirm_action", Confirm(action, action.ArgumentsDigest));
        Assert.True(result.Success, result.Text);
        Assert.Same(reviewed, Assert.Single(session.ApplyRequests));
        Assert.Equal("out:0", session.ApplyRequests[0].SourcePortId);
        Assert.Equal("in:0", session.ApplyRequests[0].TargetPortId);
        Assert.Equal(ConfirmableActionStatus.Executed, action.Status);
        Assert.False((await session.Call("confirm_action", Confirm(action, action.ArgumentsDigest))).Success);
        Assert.Single(session.ApplyRequests);
    }

    [Fact]
    public async Task RejectedDisconnectionNeverReachesTheApplyHandler()
    {
        using var session = new Session();
        var action = session.Action(await session.Call("apply_flow_patch", Arguments()));
        Assert.True(CopilotMcpConfirmationStore.Instance.Reject(action.ActionId, ReviewContext(), out _));
        Assert.False((await session.Call("confirm_action", Confirm(action, action.ArgumentsDigest))).Success);
        Assert.Equal(ConfirmableActionStatus.Rejected, action.Status);
        Assert.Empty(session.ApplyRequests);
    }
    private static Dictionary<string, JsonElement> Arguments() => new()
    {
        ["operation"] = JsonSerializer.SerializeToElement("disconnect"), ["expected_revision"] = JsonSerializer.SerializeToElement(Revision),
        ["source_node_id"] = JsonSerializer.SerializeToElement(SourceNode), ["source_port_id"] = JsonSerializer.SerializeToElement("out:0"),
        ["target_node_id"] = JsonSerializer.SerializeToElement(TargetNode), ["target_port_id"] = JsonSerializer.SerializeToElement("in:0"),
    };
    private static Dictionary<string, JsonElement> Confirm(ConfirmableAction action, string digest) => new()
    {
        ["action_id"] = JsonSerializer.SerializeToElement(action.ActionId), ["tool_name"] = JsonSerializer.SerializeToElement(action.ToolName),
        ["arguments_digest"] = JsonSerializer.SerializeToElement(digest),
    };
    private static CopilotConfirmationReviewContext ReviewContext() => new(string.Empty, string.Empty, Workspace);
    private static string Digest(IReadOnlyDictionary<string, JsonElement> arguments) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new SortedDictionary<string, string>(arguments.ToDictionary(item => item.Key, item => item.Value.GetString()!), StringComparer.Ordinal))))).ToLowerInvariant();

    private sealed class Session : IDisposable
    {
        private readonly string _source = "disconnection-test-" + Guid.NewGuid().ToString("N");
        public string PreviewText { get; } = $"Existing connection: {SourceNode}/out:0 -> {TargetNode}/in:0";
        public List<CopilotFlowPatchRequest> PreviewRequests { get; } = [];
        public List<CopilotFlowPatchRequest> ApplyRequests { get; } = [];
        public CopilotMcpToolDispatcher Dispatcher { get; }
        public ConfirmableAction[] Pending => CopilotMcpConfirmationStore.Instance.GetPendingActions()
            .Where(action => action.RequestContext.RequestSource == _source).ToArray();
        public Session(CopilotMcpToolCallResult? preview = null)
        {
            Dispatcher = new(new CopilotMcpToolEnvironment
            {
                WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot { SolutionDirectoryPath = Workspace },
                PreviewFlowPatchHandler = (request, _) => { PreviewRequests.Add(request); return Task.FromResult(preview ?? CopilotMcpToolCallResult.Ok(PreviewText)); },
                ApplyFlowPatchHandler = (request, _) => { ApplyRequests.Add(request); return Task.FromResult(CopilotMcpToolCallResult.Ok("disconnected")); },
            });
        }
        public Task<CopilotMcpToolCallResult> Call(string tool, IReadOnlyDictionary<string, JsonElement> arguments) =>
            Dispatcher.CallExternalAsync(tool, arguments, _source, CancellationToken.None);
        public ConfirmableAction Action(CopilotMcpToolCallResult result) => Assert.Single(Pending, action => action.ActionId == result.ApprovalActionId);
        public void Dispose()
        {
            foreach (var action in Pending)
                CopilotMcpConfirmationStore.Instance.Cancel(action.ActionId, out _, "Disconnection test cleanup.");
        }
    }
}
