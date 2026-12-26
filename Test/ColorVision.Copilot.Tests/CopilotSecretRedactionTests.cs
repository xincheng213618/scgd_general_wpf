using ColorVision.Copilot.Mcp;
using System.Text;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotSecretRedactionTests
{
    [Fact]
    public async Task ToolExceptionIsRedactedBeforeTerminalResultIsPublished()
    {
        const string credential = "raw-mcp-secret-1234567890";
        var events = new List<CopilotAgentEvent>();
        var outcome = await new CopilotToolExecutor().ExecuteAsync(
            new CopilotToolInvocation
            {
                CallId = "secret-bearing-tool-failure",
                Round = 1,
                Attempt = 1,
                MaxAttempts = 1,
                RuntimeName = "test",
                Tool = new SecretBearingFailureTool(credential),
                AgentRequest = new CopilotAgentRequest
                {
                    Mode = CopilotAgentMode.Auto,
                    UserText = "exercise exception normalization",
                },
            },
            events.Add,
            CancellationToken.None);

        Assert.False(outcome.Result.Success);
        Assert.Contains("token=<redacted>", outcome.Result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(credential, outcome.Result.ErrorMessage, StringComparison.Ordinal);
        Assert.True(outcome.Result.ErrorMessage.Length <= CopilotUserFacingErrorFormatter.MaximumMessageLength);

        var terminal = Assert.Single(events, item => item.Type == CopilotAgentEventType.ToolResult);
        Assert.Equal(outcome.Result.ErrorMessage, terminal.ToolResult?.ErrorMessage);
        Assert.DoesNotContain(credential, terminal.ToolResult?.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void OutputArchiveRedactsStandaloneCredentialsAcrossAppendAndPageBoundaries()
    {
        const string source = " trace-before[sk-A0b1C2d3E4f5G6h7I8j9]; trace-after\r\n";
        const string expected = " trace-before[<redacted>]; trace-after\r\n";
        Assert.Equal(expected, CopilotMcpAuditLogger.RedactText(source));
        using var archive = CopilotTemporaryRedactedOutputArchive.TryCreate("BackgroundOutput", "stdout");
        Assert.NotNull(archive);
        foreach (var character in source)
            archive!.Append(character.ToString());
        archive!.Complete();

        var combined = new StringBuilder();
        var offset = 0;
        while (true)
        {
            var page = archive.Read(offset, maximumCharacters: 7, CancellationToken.None);
            Assert.True(page.Available, page.ErrorMessage);
            Assert.True(page.NextOffsetCharacters > offset);
            combined.Append(page.Content);
            offset = page.NextOffsetCharacters;
            if (page.EndOfAvailableOutput)
                break;
        }

        Assert.Equal(expected, combined.ToString());
        Assert.False(archive.IsTruncated);
    }

    private sealed class SecretBearingFailureTool(string credential) : ICopilotTool
    {
        public string Name => "SecretBearingFailureTool";

        public string Description => "Throws a test exception containing a credential.";

        public bool CanHandle(CopilotAgentRequest request) => true;

        public Task<CopilotToolResult> ExecuteAsync(
            CopilotAgentRequest request,
            CopilotAgentToolInput toolInput,
            CancellationToken cancellationToken)
        {
            return Task.FromException<CopilotToolResult>(new InvalidOperationException(
                $"Remote tool failed with token={credential}. {new string('x', 1_000)}"));
        }
    }
}
