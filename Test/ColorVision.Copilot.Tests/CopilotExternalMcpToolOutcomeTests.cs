using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotExternalMcpToolOutcomeTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task LostWriteResponseRetainsUnknownOutcomeAfterTheServerPerformedItsWork()
    {
        using var handler = new McpHandler(ResponseMode.SendFailure);
        await using var lease = await DiscoverAsync(handler);
        var tool = Assert.Single(lease.Tools);
        var events = new ConcurrentQueue<CopilotAgentEvent>();

        var outcome = await new CopilotToolExecutor().ExecuteAsync(
            CreateInvocation(tool), events.Enqueue, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(1, handler.ToolCallCount);
        Assert.Equal(1, handler.CompletedServerWorkCount);
        Assert.False(outcome.Result.Success);
        Assert.Equal(CopilotToolFailureKind.OutcomeUnknown, outcome.Result.FailureKind);
        Assert.Equal(CopilotToolFailureCode.OutcomeUnknown, outcome.Result.FailureCode);
        Assert.False(outcome.Execution.RetryEligible);
    }

    [Fact]
    public async Task ExplicitToolResponseRemainsAnAuthoritativeResult()
    {
        using var handler = new McpHandler(ResponseMode.Success);
        await using var lease = await DiscoverAsync(handler);

        var outcome = await new CopilotToolExecutor().ExecuteAsync(
            CreateInvocation(Assert.Single(lease.Tools)), _ => { }, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(1, handler.ToolCallCount);
        Assert.True(outcome.Result.Success);
        Assert.Equal("Operation completed.", outcome.Result.Content);
        Assert.False(outcome.Execution.RetryEligible);
    }

    [Fact]
    public async Task WriteWithoutApprovalDoesNotCrossTheRemoteCallBoundary()
    {
        using var handler = new McpHandler(ResponseMode.SendFailure);
        await using var lease = await DiscoverAsync(handler);

        var outcome = await new CopilotToolExecutor().ExecuteAsync(
            CreateInvocation(Assert.Single(lease.Tools), approvalGranted: false), _ => { }, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(outcome.Result.Success);
        Assert.NotEqual(CopilotToolFailureKind.OutcomeUnknown, outcome.Result.FailureKind);
        Assert.Equal(0, handler.ToolCallCount);
        Assert.Equal(0, handler.CompletedServerWorkCount);
    }

    [Fact]
    public async Task InvalidArgumentsDoNotCrossTheRemoteCallBoundary()
    {
        using var handler = new McpHandler(ResponseMode.SendFailure);
        await using var lease = await DiscoverAsync(handler);

        var outcome = await new CopilotToolExecutor().ExecuteAsync(
            CreateInvocation(Assert.Single(lease.Tools), input: CopilotAgentToolInput.Empty), _ => { }, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(CopilotToolFailureKind.Validation, outcome.Result.FailureKind);
        Assert.NotEqual(CopilotToolFailureCode.OutcomeUnknown, outcome.Result.FailureCode);
        Assert.Equal(0, handler.ToolCallCount);
        Assert.Equal(0, handler.CompletedServerWorkCount);
    }

    [Fact]
    public async Task CancellationBeforeAnApprovedCallDoesNotDispatchRemoteWork()
    {
        using var handler = new McpHandler(ResponseMode.SendFailure);
        await using var lease = await DiscoverAsync(handler);
        var tool = Assert.IsAssignableFrom<ICopilotFrameworkApprovedTool>(Assert.Single(lease.Tools));
        var invocation = CreateInvocation(tool);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.ExecuteApprovedAsync(
            invocation.AgentRequest, invocation.ToolInput, new CancellationToken(canceled: true)));

        Assert.Equal(0, handler.ToolCallCount);
        Assert.Equal(0, handler.CompletedServerWorkCount);
    }

    private static async Task<CopilotExternalToolLease> DiscoverAsync(
        McpHandler handler, CopilotMcpClientAccessPolicy accessPolicy = CopilotMcpClientAccessPolicy.RequireApproval)
    {
        var name = "outcome-" + Guid.NewGuid().ToString("N");
        var provider = new CopilotMcpToolProvider(new CopilotMcpToolDiscoveryCache(), new CopilotCapabilityCatalog(), handler.CreateClient);
        var lease = await provider.DiscoverAsync(new CopilotAgentRequest
        {
            ExternalMcpServers = [new CopilotMcpClientServerConfig
            {
                Name = name,
                Endpoint = "https://mcp.example.test/" + name,
                AccessPolicy = accessPolicy,
            }],
        }, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Single(lease.Tools);
        return lease;
    }

    private static CopilotToolInvocation CreateInvocation(
        ICopilotTool tool, bool approvalGranted = true, CopilotAgentToolInput? input = null) => new()
    {
        CallId = "mcp-outcome-call",
        Round = 1,
        Attempt = 1,
        MaxAttempts = 2,
        RuntimeName = "test",
        Tool = tool,
        FrameworkApprovalGranted = approvalGranted,
        AgentRequest = new CopilotAgentRequest { Mode = CopilotAgentMode.Auto, UserText = "Run the requested external operation." },
        ToolInput = input ?? new CopilotAgentToolInput { Arguments = new Dictionary<string, object?> { ["operationId"] = "test-operation" } },
    };

    private enum ResponseMode { Success, SendFailure }

    private sealed class McpHandler(ResponseMode responseMode) : HttpMessageHandler
    {
        private int _toolCallCount;
        private int _completedServerWorkCount;
        public int ToolCallCount => Volatile.Read(ref _toolCallCount);
        public int CompletedServerWorkCount => Volatile.Read(ref _completedServerWorkCount);
        public HttpClient CreateClient() => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            Assert.Null(request.Headers.Authorization);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = payload.RootElement;
            var method = root.GetProperty("method").GetString();
            if (method is "notifications/initialized" or "notifications/cancelled")
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            var id = root.GetProperty("id").Clone();
            if (method == "server/discover")
                return JsonResponse(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } });
            if (method == "initialize")
            {
                return JsonResponse(new
                {
                    jsonrpc = "2.0", id,
                    result = new
                    {
                        protocolVersion = root.GetProperty("params").GetProperty("protocolVersion").GetString(),
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "fake-mcp", version = "1.0" },
                    },
                });
            }
            if (method == "tools/list")
            {
                return JsonResponse(new
                {
                    jsonrpc = "2.0", id,
                    result = new
                    {
                        tools = new[] { new
                        {
                            name = "run_operation",
                            description = "Run an operation in the fake MCP test handler.",
                            inputSchema = new
                            {
                                type = "object",
                                properties = new
                                {
                                    operationId = new { type = "string" },
                                    options = new
                                    {
                                        type = "object",
                                        properties = new { mode = new { type = "string", @enum = new[] { "safe" } } },
                                        additionalProperties = false,
                                    },
                                },
                                required = new[] { "operationId" },
                                additionalProperties = false,
                            },
                        } },
                    },
                });
            }
            Assert.Equal("tools/call", method);
            Assert.Equal("test-operation", root.GetProperty("params").GetProperty("arguments").GetProperty("operationId").GetString());
            Interlocked.Increment(ref _toolCallCount);
            Interlocked.Increment(ref _completedServerWorkCount);
            if (responseMode == ResponseMode.SendFailure)
                throw new IOException("The response connection was lost after the fake server completed its work.");
            return JsonResponse(new
            {
                jsonrpc = "2.0", id,
                result = new { isError = false, content = new[] { new { type = "text", text = "Operation completed." } } },
            });
        }

        private static HttpResponseMessage JsonResponse(object payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
    }
}
