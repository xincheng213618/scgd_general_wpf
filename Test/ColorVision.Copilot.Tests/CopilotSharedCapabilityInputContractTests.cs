using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotSharedCapabilityInputContractTests
{
    [Fact]
    public void StructuredAgentInputsBindMcpStyleNamesAndFileCoordinates()
    {
        Assert.True(
            CopilotSharedCapabilityCatalog.RecentLog.AgentInputSchema.TryBind(
                new Dictionary<string, object?>
                {
                    ["query"] = "timeout",
                    ["max_lines"] = 175,
                },
                out var logInput,
                out var logError),
            logError);
        Assert.Equal("timeout", logInput.Query);
        Assert.Equal(175, logInput.GetInt32Argument("max_lines"));

        Assert.True(
            CopilotSharedCapabilityCatalog.ReadAllowedFile.AgentInputSchema.TryBind(
                new Dictionary<string, object?>
                {
                    ["path"] = "ColorVision/Copilot/CopilotChatViewModel.cs",
                    ["start_line"] = 20,
                    ["start_column"] = 3,
                    ["end_line"] = 40,
                },
                out var fileInput,
                out var fileError),
            fileError);
        Assert.Equal(20, fileInput.StartLine);
        Assert.Equal(3, fileInput.StartColumn);
        Assert.Equal(40, fileInput.EndLine);

        Assert.False(
            CopilotSharedCapabilityCatalog.ReadAllowedFile.AgentInputSchema.TryBind(
                new Dictionary<string, object?> { ["start_column"] = 3 },
                out _,
                out var invalidRangeError));
        Assert.Contains("requires", invalidRangeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StructuredAgentInputsRecursivelyEnforceTheSharedJsonSchemaValidator()
    {
        var schema = CopilotToolInputSchema.FromJsonSchema(
            JsonSerializer.Deserialize<JsonElement>(
                """
                {
                  "type": "object",
                  "properties": {
                    "config": {
                      "type": "object",
                      "properties": {
                        "name": { "type": "string", "minLength": 1 }
                      },
                      "required": ["name"],
                      "additionalProperties": false
                    },
                    "modes": {
                      "type": "array",
                      "items": { "type": "string", "enum": ["safe", "fast"] },
                      "minItems": 1
                    }
                  },
                  "required": ["config", "modes"],
                  "additionalProperties": false
                }
                """));

        Assert.False(schema.TryBind(
            new Dictionary<string, object?>
            {
                ["config"] = new Dictionary<string, object?>
                {
                    ["name"] = "valid",
                    ["unexpected"] = true,
                },
                ["modes"] = new[] { "safe" },
            },
            out _,
            out var nestedError));
        Assert.Contains("config.unexpected", nestedError, StringComparison.Ordinal);

        Assert.False(schema.TryBind(
            new Dictionary<string, object?>
            {
                ["config"] = new Dictionary<string, object?> { ["name"] = "valid" },
                ["modes"] = new[] { "unsafe" },
            },
            out _,
            out var arrayError));
        Assert.Contains("modes[0]", arrayError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyCreateFlowQueryStillMapsToTheStructuredCapability()
    {
        var invoker = new RecordingInvoker();
        var tool = new CopilotCreateFlowTool(invoker);

        var result = await tool.ExecuteAsync(
            new CopilotAgentRequest
            {
                ConversationId = "conversation:test",
                TaskId = "task:test",
                UserText = "创建流程",
                Mode = CopilotAgentMode.Auto,
            },
            new CopilotAgentToolInput { Query = "LegacyFlow" },
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("LegacyFlow", invoker.Arguments["name"].GetString());
    }

    [Fact]
    public void ApplicationCapabilityResultAdapterPreservesApprovalAndFailureSemantics()
    {
        var approval = new CopilotToolApprovalInfo
        {
            ActionId = "approval:1",
            Title = "Confirm",
        };
        var waiting = CopilotApplicationCapabilityInvocation.ToToolResult(
            new CopilotApplicationCapabilityCallResult
            {
                Content = "approval detail",
                Approval = approval,
            },
            "ExampleTool",
            "completed",
            "failed",
            "waiting");
        var failed = CopilotApplicationCapabilityInvocation.ToToolResult(
            new CopilotApplicationCapabilityCallResult
            {
                Content = "denied",
                ErrorCode = "policy_denied",
                FailureKind = CopilotToolFailureKind.Authorization,
            },
            "ExampleTool",
            "completed",
            "failed");

        Assert.True(waiting.Success);
        Assert.Equal("waiting", waiting.Summary);
        Assert.Same(approval, waiting.Approval);
        Assert.Empty(waiting.ErrorMessage);
        Assert.False(failed.Success);
        Assert.Equal("failed", failed.Summary);
        Assert.Equal("denied", failed.ErrorMessage);
        Assert.Equal("policy_denied", failed.FailureCode);
        Assert.Equal(CopilotToolFailureKind.Authorization, failed.FailureKind);
    }

    private sealed class RecordingInvoker : ICopilotApplicationCapabilityInvoker
    {
        public Dictionary<string, JsonElement> Arguments { get; private set; } =
            new Dictionary<string, JsonElement>();

        public Task<CopilotApplicationCapabilityCallResult> InvokeAsync(
            string capabilityName,
            IReadOnlyDictionary<string, JsonElement>? arguments,
            CopilotApplicationCapabilityCaller caller,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Arguments = (arguments ?? new Dictionary<string, JsonElement>())
                .ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value.Clone(),
                    StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(new CopilotApplicationCapabilityCallResult
            {
                Success = true,
                Content = "ok",
            });
        }
    }
}
