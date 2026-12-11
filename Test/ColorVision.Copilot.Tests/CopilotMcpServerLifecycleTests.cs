using ColorVision.Copilot.Mcp;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotMcpServerLifecycleTests
{
    [Theory]
    [InlineData(false, "test-token")]
    [InlineData(true, "")]
    public async Task DisabledOrUnauthenticatedServerDoesNotStartListening(bool enabled, string token)
    {
        using var server = new CopilotMcpServer();
        Assert.False(server.IsRunning);

        server.ApplySettings(new CopilotMcpRuntimeSettings { Enabled = enabled, BearerToken = token });
        Assert.False(server.IsRunning);

        server.Stop();
        Assert.False(server.IsRunning);
        Assert.True(await server.ShutdownAsync());
        server.ApplySettings(new CopilotMcpRuntimeSettings { Enabled = true, BearerToken = "test-token" });
        Assert.False(server.IsRunning);
        server.Dispose();
        Assert.False(server.IsRunning);
    }

    [Fact]
    public async Task TokenRotationAndRestartInvalidateExistingSessions()
    {
        const string originalToken = "test-token";
        const string rotatedToken = "rotated-token";
        using var server = new CopilotMcpServer();
        var port = GetAvailablePort();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(5),
        };

        server.ApplySettings(CreateSettings(originalToken));
        Assert.True(server.IsRunning);
        string originalSession = await InitializeAsync(originalToken);

        server.ApplySettings(CreateSettings(originalToken));
        Assert.Equal(HttpStatusCode.OK, await PingAsync(originalToken, originalSession));

        server.ApplySettings(CreateSettings(rotatedToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await PingAsync(originalToken, originalSession));
        Assert.Equal(HttpStatusCode.NotFound, await PingAsync(rotatedToken, originalSession));
        string sessionBeforeStop = await InitializeAsync(rotatedToken);
        Assert.Equal(HttpStatusCode.OK, await PingAsync(rotatedToken, sessionBeforeStop));
        server.Stop();
        Assert.False(server.IsRunning);

        server.ApplySettings(CreateSettings(rotatedToken));
        Assert.True(server.IsRunning);
        Assert.Equal(HttpStatusCode.NotFound, await PingAsync(rotatedToken, sessionBeforeStop));
        string currentSession = await InitializeAsync(rotatedToken);
        Assert.Equal(HttpStatusCode.OK, await PingAsync(rotatedToken, currentSession));
        Assert.True(await server.ShutdownAsync());

        CopilotMcpRuntimeSettings CreateSettings(string bearerToken) => new()
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = port,
            BearerToken = bearerToken,
        };

        async Task<string> InitializeAsync(string bearerToken)
        {
            const string body = """
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"lifecycle-test","version":"1.0"}}}
                """;
            using var response = await SendAsync(body, bearerToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return Assert.Single(response.Headers.GetValues("Mcp-Session-Id"));
        }

        async Task<HttpStatusCode> PingAsync(string bearerToken, string session)
        {
            const string body = """{"jsonrpc":"2.0","id":2,"method":"ping"}""";
            using var response = await SendAsync(body, bearerToken, session);
            return response.StatusCode;
        }

        async Task<HttpResponseMessage> SendAsync(string body, string bearerToken, string? session = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "mcp")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            if (session != null)
            {
                request.Headers.Add("Mcp-Session-Id", session);
                request.Headers.Add("MCP-Protocol-Version", "2025-03-26");
            }
            return await http.SendAsync(request);
        }
    }

    [Fact]
    public async Task ShutdownCancelsActiveClientsAndPermanentlyStopsListener()
    {
        using var server = new CopilotMcpServer();
        var port = GetAvailablePort();
        server.ApplySettings(new CopilotMcpRuntimeSettings
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = port,
            BearerToken = "test-token",
        });
        using var client = new TcpClient();

        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            "POST /mcp HTTP/1.1\r\nHost: localhost\r\n"));
        await WaitForActiveClientAsync(server);

        Assert.True(await server.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(server.IsRunning);
        Assert.Equal(0, server.ActiveClientCount);

        server.ApplySettings(new CopilotMcpRuntimeSettings
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = port,
            BearerToken = "test-token",
        });
        Assert.False(server.IsRunning);
        Assert.True(await server.ShutdownAsync());
    }

    private static async Task WaitForActiveClientAsync(CopilotMcpServer server)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (server.ActiveClientCount == 0 && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Equal(1, server.ActiveClientCount);
    }

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
