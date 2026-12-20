using ColorVision.Copilot.Mcp;
using ColorVision.UI.Tests;
using System.Globalization;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotMcpRequestIdentityTests
{
    private const string BearerToken = "test-colorvision-mcp-session-token";
    private const string LoopbackSource = "tcp://127.0.0.1";
    private const string WorkspacePath = @"C:\ColorVision\SessionIsolation";

    [Fact]
    public async Task InvalidBearerTokenIsRejectedBeforeSessionResolution()
    {
        var sessionStore = new CopilotMcpClientSessionStore();
        var handler = CreateHandler(sessionStore);
        var request = CreateInitializeRequest(bearerToken: "invalid-token");

        var response = await handler.HandleAsync(request, CancellationToken.None);

        Assert.Equal(401, response.StatusCode);
        Assert.Contains("Unauthorized ColorVision MCP request", response.Body, StringComparison.Ordinal);
        Assert.False(response.Headers.ContainsKey(CopilotMcpRequestHandler.SessionHeaderName));
    }

    [Fact]
    public async Task ApprovedActionCannotBeConfirmedByAnotherSessionOnTheSameLoopbackAddress()
    {
        var language = WpfTestHost.Invoke(() => CultureInfo.CurrentUICulture.Name);
        var sessionStore = new CopilotMcpClientSessionStore();
        var handler = CreateHandler(sessionStore);
        var firstSessionId = GetSessionId(await handler.HandleAsync(CreateInitializeRequest(), CancellationToken.None));
        var secondSessionId = GetSessionId(await handler.HandleAsync(CreateInitializeRequest(), CancellationToken.None));
        var createActionResponse = await handler.HandleAsync(
            CreateRequest(
                "POST",
                JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 3,
                    method = "tools/call",
                    @params = new { name = "set_language", arguments = new { language } },
                }),
                firstSessionId),
            CancellationToken.None);
        var approvalText = ReadToolText(createActionResponse);
        var actionId = ReadField(approvalText, "action_id");
        var argumentsDigest = ReadField(approvalText, "arguments_digest");
        var action = Assert.Single(
            CopilotMcpConfirmationStore.Instance.GetPendingActions(),
            item => string.Equals(item.ActionId, actionId, StringComparison.Ordinal));

        try
        {
            Assert.True(sessionStore.TryResolve(firstSessionId, LoopbackSource, out var firstSession));
            Assert.True(sessionStore.TryResolve(secondSessionId, LoopbackSource, out var secondSession));
            Assert.Equal(firstSession!.CallerIdentity, action.RequestContext.RequestSource);
            Assert.NotEqual(firstSession.CallerIdentity, secondSession!.CallerIdentity);
            Assert.DoesNotContain(firstSessionId, action.RequestContext.RequestSource, StringComparison.Ordinal);
            Assert.True(CopilotMcpConfirmationStore.Instance.Approve(
                action.ActionId,
                new CopilotConfirmationReviewContext(string.Empty, string.Empty, WorkspacePath),
                out _));

            var secondSessionAttempt = await handler.HandleAsync(
                CreateRequest("POST", CreateConfirmActionRequest(actionId, argumentsDigest), secondSessionId),
                CancellationToken.None);

            Assert.Equal(200, secondSessionAttempt.StatusCode);
            Assert.True(ReadIsError(secondSessionAttempt));
            Assert.Contains("different MCP caller/source", ReadToolText(secondSessionAttempt), StringComparison.Ordinal);
            Assert.Equal(ConfirmableActionStatus.Approved, action.Status);

            var firstSessionAttempt = await handler.HandleAsync(
                CreateRequest("POST", CreateConfirmActionRequest(actionId, argumentsDigest), firstSessionId),
                CancellationToken.None);

            Assert.Equal(200, firstSessionAttempt.StatusCode);
            Assert.False(ReadIsError(firstSessionAttempt));
            Assert.Equal(ConfirmableActionStatus.Executed, action.Status);
            var result = ReadToolText(firstSessionAttempt);
            Assert.Contains("[Current Language]", result);
            Assert.Contains($"({language})", result);
        }
        finally
        {
            CopilotMcpConfirmationStore.Instance.Cancel(action.ActionId, out _);
        }
    }

    private static CopilotMcpRequestHandler CreateHandler(CopilotMcpClientSessionStore sessionStore)
    {
        return new CopilotMcpRequestHandler(
            () => new CopilotMcpRuntimeSettings
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = 38473,
                BearerToken = BearerToken,
            },
            new CopilotMcpToolDispatcher(new CopilotMcpToolEnvironment
            {
                WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot
                {
                    SolutionDirectoryPath = WorkspacePath,
                    SearchRootPaths = [WorkspacePath],
                },
            }),
            sessionStore);
    }

    private static CopilotMcpHttpRequest CreateInitializeRequest(
        string? sessionId = null,
        string? bearerToken = null)
    {
        return CreateRequest(
            "POST",
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"session-test","version":"1.0"}}}""",
            sessionId,
            bearerToken: bearerToken);
    }

    private static CopilotMcpHttpRequest CreateRequest(
        string method,
        string body,
        string? sessionId = null,
        string? protocolVersion = null,
        string? bearerToken = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Bearer " + (bearerToken ?? BearerToken),
        };
        if (!string.IsNullOrWhiteSpace(sessionId))
            headers[CopilotMcpRequestHandler.SessionHeaderName] = sessionId;
        if (!string.IsNullOrWhiteSpace(protocolVersion))
            headers[CopilotMcpRequestHandler.ProtocolVersionHeaderName] = protocolVersion;

        return new CopilotMcpHttpRequest
        {
            Method = method,
            Path = "/mcp",
            Headers = headers,
            Body = body,
            CallerSource = LoopbackSource,
        };
    }

    private static string CreateConfirmActionRequest(string actionId, string argumentsDigest)
    {
        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "tools/call",
            @params = new
            {
                name = "confirm_action",
                arguments = new
                {
                    action_id = actionId,
                    tool_name = "set_language",
                    arguments_digest = argumentsDigest,
                },
            },
        });
    }

    private static string GetSessionId(CopilotMcpHttpResponse response)
    {
        Assert.True(response.Headers.TryGetValue(CopilotMcpRequestHandler.SessionHeaderName, out var sessionId));
        return Assert.IsType<string>(sessionId);
    }

    private static string ReadToolText(CopilotMcpHttpResponse response)
    {
        using var document = JsonDocument.Parse(response.Body);
        return document.RootElement
            .GetProperty("result")
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString() ?? string.Empty;
    }

    private static bool ReadIsError(CopilotMcpHttpResponse response)
    {
        using var document = JsonDocument.Parse(response.Body);
        return document.RootElement.GetProperty("result").GetProperty("isError").GetBoolean();
    }

    private static string ReadField(string text, string fieldName)
    {
        var prefix = fieldName + ":";
        var line = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
            .First(item => item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return line[(line.IndexOf(':') + 1)..].Trim();
    }
}
