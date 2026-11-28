using ColorVision.UI.Desktop.Marketplace;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class MarketplaceBatchVersionTests
{
    private const string CompleteResult = """
        [{"pluginId":"First","latestVersion":"2.0","status":"ok"},{"pluginId":"Missing","latestVersion":null,"status":"missing"}]
        """;

    [Theory]
    [InlineData("null")]
    [InlineData("""[{"pluginId":"First","latestVersion":"3.0","status":"ok"}]""")]
    [InlineData("""[{"pluginId":"First","latestVersion":"3.0"},{"pluginId":"Missing","latestVersion":null,"status":"missing"}]""")]
    public async Task InvalidBatchResponseDoesNotReplaceTheLastGoodResult(string invalidPayload)
    {
        using var server = new BatchVersionServer();
        var client = new MarketplaceClient();

        await Assert.ThrowsAsync<InvalidDataException>(() => server.CheckAsync(client, invalidPayload));

        Dictionary<string, string?> complete = await server.CheckAsync(client, CompleteResult);
        Assert.Equal("2.0", complete["First"]);
        Assert.Null(complete["Missing"]);

        Dictionary<string, string?> fallback = await server.CheckAsync(client, invalidPayload);
        Assert.Equal("2.0", fallback["First"]);
        Assert.Null(fallback["Missing"]);
    }

    [Theory]
    [InlineData("[]", null)]
    [InlineData("""[{"pluginId":"First","latestVersion":"2.0"}]""", "2.0")]
    public async Task StatuslessLegacyResponseCanOmitMissingPlugins(string payload, string? firstVersion)
    {
        using var server = new BatchVersionServer();

        Dictionary<string, string?> result = await server.CheckAsync(new MarketplaceClient(), payload);

        Assert.Equal(firstVersion, result.GetValueOrDefault("First"));
        Assert.DoesNotContain("Missing", result.Keys);
    }

    private sealed class BatchVersionServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _url;

        public BatchVersionServer()
        {
            _listener.Start();
            _url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        }

        public async Task<Dictionary<string, string?>> CheckAsync(MarketplaceClient client, string payload)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<Dictionary<string, string?>> result = client.BatchVersionCheckAsync(["First", "Missing"], cancellationToken: timeout.Token, sourceUrl: _url);
            using TcpClient connection = await _listener.AcceptTcpClientAsync(timeout.Token);
            using NetworkStream stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            Assert.StartsWith("POST /api/plugins/batch-version-check ", await reader.ReadLineAsync(timeout.Token));
            int contentLength = 0;
            const string lengthHeader = "Content-Length:";
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } header)
            {
                if (header.StartsWith(lengthHeader, StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(header.AsSpan(lengthHeader.Length), CultureInfo.InvariantCulture);
            }
            var requestBody = new char[contentLength];
            Assert.Equal(contentLength, await reader.ReadBlockAsync(requestBody.AsMemory(), timeout.Token));

            byte[] body = Encoding.UTF8.GetBytes(payload);
            byte[] responseHeader = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(responseHeader, timeout.Token);
            await stream.WriteAsync(body, timeout.Token);
            return await result;
        }

        public void Dispose() => _listener.Stop();
    }
}
