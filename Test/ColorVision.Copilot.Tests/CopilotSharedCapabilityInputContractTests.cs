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
}
