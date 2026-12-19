using ColorVision.Copilot.Mcp;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotLocalMcpDiagnosticLifecycleTests : IDisposable
{
    private const string BearerToken = "local-mcp-lifecycle-test-token";
    private readonly string _rootDirectory = Path.Combine(Path.GetTempPath(), "ColorVisionLocalMcpDiagnostic-" + Guid.NewGuid().ToString("N"));

    public CopilotLocalMcpDiagnosticLifecycleTests() => Directory.CreateDirectory(_rootDirectory);

    [Theory]
    [InlineData("invalid-port")]
    [InlineData("token")]
    [InlineData("close")]
    public async Task DraftChangesOrCloseCancelOutstandingStatusRequest(string change)
    {
        using var handler = new DeferredDiagnosticHandler();
        using var client = new HttpClient(handler);
        using var viewModel = CreateViewModel(client);
        var diagnostic = viewModel.TestMcpConnectionAsync();
        await handler.StatusRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        ChangeDraft(viewModel, change);
        var expectedNotice = viewModel.SettingsStatusText;
        var expectedStatus = viewModel.McpStatusText;
        var expectedTestText = viewModel.McpConnectionTestText;
        await diagnostic.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(handler.RequestWasCancelled);
        Assert.False(viewModel.IsTestingMcpConnection);
        Assert.Equal(expectedNotice, viewModel.SettingsStatusText);
        Assert.Equal(expectedStatus, viewModel.McpStatusText);
        Assert.Equal(expectedTestText, viewModel.McpConnectionTestText);
        Assert.DoesNotContain("Connection failed:", viewModel.McpConnectionTestText, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(_rootDirectory));
    }

    private CopilotSettingsViewModel CreateViewModel(HttpClient client)
    {
        var config = new CopilotConfig
        {
            SchemaVersion = CopilotConfig.CurrentSchemaVersion,
            McpBearerToken = BearerToken,
            McpPort = CopilotConfig.DefaultMcpPort,
            McpEnabled = false,
        };
        config.EnsureInitialized();
        var configHandler = new ConfigHandler { ConfigFilePath = Path.Combine(_rootDirectory, "ColorVisionConfig.json") };
        configHandler.Configs[typeof(CopilotConfig)] = config;
        return new CopilotSettingsViewModel(configHandler,
            new CopilotChatState(), mcpHttpClient: client);
    }

    private static void ChangeDraft(CopilotSettingsViewModel viewModel, string change)
    {
        switch (change)
        {
            case "invalid-port":
                viewModel.McpPortText = "invalid";
                break;
            case "token":
                viewModel.McpBearerToken = "changed-test-token";
                break;
            case "close":
                viewModel.Dispose();
                break;
            default:
                throw new InvalidOperationException("Unknown MCP draft transition.");
        }
    }

    public void Dispose() => Directory.Delete(_rootDirectory, recursive: true);

    private sealed class DeferredDiagnosticHandler : HttpMessageHandler
    {
        private readonly CopilotMcpRequestHandler _server;
        public TaskCompletionSource StatusRequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RequestWasCancelled { get; private set; }

        public DeferredDiagnosticHandler()
        {
            var settings = new CopilotMcpRuntimeSettings { Enabled = true, BearerToken = BearerToken };
            _server = new CopilotMcpRequestHandler(() => settings, new CopilotMcpToolDispatcher(new CopilotMcpToolEnvironment
            {
                RuntimeSettingsProvider = () => settings,
                ServerRunningProvider = () => true,
                ServerStatusMessageProvider = () => "Local MCP lifecycle fixture running.",
                ActiveCopilotRunCountProvider = () => 0,
                QueuedCopilotRunCountProvider = () => 0,
            }));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var payload = JsonDocument.Parse(body);
            var isStatusRequest = payload.RootElement.GetProperty("method").GetString() == "tools/call";
            if (isStatusRequest)
            {
                StatusRequestStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    RequestWasCancelled = true;
                    throw;
                }
            }

            var result = await _server.HandleAsync(new CopilotMcpHttpRequest
            {
                Method = request.Method.Method,
                Path = request.RequestUri!.AbsolutePath,
                Headers = request.Headers.ToDictionary(header => header.Key, header => string.Join(", ", header.Value), StringComparer.OrdinalIgnoreCase),
                Body = body,
                CallerSource = "tcp://127.0.0.1",
            }, cancellationToken).ConfigureAwait(false);
            var response = new HttpResponseMessage((HttpStatusCode)result.StatusCode)
            {
                Content = new StringContent(result.Body, Encoding.UTF8, "application/json"),
            };
            foreach (var header in result.Headers)
                response.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return response;
        }
    }
}
