using ColorVision.ToolPlugins.UpdateRelay;
using ColorVision.UI.Desktop.Feedback;
using ColorVision.UI.Marketplace;
using ColorVision.Update;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ColorVision.UI.Tests;

[Collection(nameof(MarketplaceConfig))]
public sealed class UpdateRelayTests
{
    [Fact]
    public void ExistingUpdateSourceRequiresExplicitActivationAndRemovalRevokesFeedback()
    {
        var handler = ConfigHandler.GetInstance();
        var config = UpdateNetworkConfig.Instance;
        string oldPath = handler.ConfigFilePath;
        string oldSetting = config.UpdateServerUrls;
        string? oldRelay = config.FeedbackRelayUrl;
        var sources = MarketplaceConfig.ServiceBaseUrls;
        string active = MarketplaceConfig.UpdateSourceUrl;
        string path = Path.Combine(Path.GetTempPath(), $"cv-relay-{Guid.NewGuid():N}.json");
        try
        {
            handler.ConfigFilePath = path;
            string address = UpdateRelayConfiguration.GetClientUrl("192.0.2.19", 18080);
            config.UpdateServerUrls = $"file:///C:/offline; {address}; https://mirror.example.test";
            MarketplaceConfig.SetActiveServiceBaseUrl(address);
            Assert.Null(config.GetFeedbackRelay());

            Assert.True(UpdateRelayConfiguration.AddClientSource(address));
            Assert.False(UpdateRelayConfiguration.AddClientSource(address));
            Assert.Equal(3, MarketplaceConfig.ServiceBaseUrls.Count);
            var reloaded = new ConfigHandler();
            reloaded.LoadConfigs(path);
            Assert.Equal("192.0.2.19:18080", reloaded.GetRequiredService<UpdateNetworkConfig>().GetFeedbackRelay()?.ToString());

            // A file cannot be the parent directory of the next configuration file.
            handler.ConfigFilePath = Path.Combine(path, "unwritable.json");
            Assert.Throws<InvalidOperationException>(() => UpdateRelayConfiguration.AddClientSource("http://192.0.2.20:9998"));
            Assert.Equal("192.0.2.19:18080", config.GetFeedbackRelay()?.ToString());
            Assert.Equal(address, MarketplaceConfig.UpdateSourceUrl);
            Assert.Equal(3, MarketplaceConfig.ServiceBaseUrls.Count);
            handler.ConfigFilePath = path;
            Assert.True(UpdateRelayConfiguration.RemoveClientSource(address));
            Assert.Null(config.GetFeedbackRelay());
            config.UpdateServerUrls = address;
            Assert.Null(config.GetFeedbackRelay());
        }
        finally
        {
            handler.ConfigFilePath = oldPath;
            config.UpdateServerUrls = oldSetting;
            config.FeedbackRelayUrl = oldRelay;
            MarketplaceConfig.SetServiceBaseUrls(sources);
            MarketplaceConfig.SetActiveServiceBaseUrl(active);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ProbeAndTextFeedbackReachTheEnteredPortWithTheOfficialHost()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var relay = (IPEndPoint)listener.LocalEndpoint;
        var endpoint = UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint;
        string? saved = UpdateNetworkConfig.Instance.FeedbackRelayUrl;
        var probe = UpdateRelayConfiguration.TestSourceAsync($"http://{relay}", timeout.Token);
        await RespondAsync(listener, "GET /api/app/latest-version", """{"version":"1.2.3.4"}""", timeout.Token);
        Assert.Equal("1.2.3.4", await probe);
        Assert.Equal(saved, UpdateNetworkConfig.Instance.FeedbackRelayUrl);

        string deviceId = new('a', 64);
        var upload = FeedbackUploadClient.SendLegacyAsync(endpoint, new() { ["message"] = "offline-text" }, [], deviceId, relay, timeout.Token);
        var request = await RespondAsync(listener, "POST /api/feedback", """{"feedbackId":"receipt"}""", timeout.Token);
        Assert.Contains("offline-text", request.Body);
        Assert.Equal(deviceId, request.Headers["X-Update-Device-Id"]);
        Assert.Equal("receipt", await upload);
    }

    [Fact]
    public async Task RelayResumesAtServerOffsetWithSameKeyAndWaitsForFinalReceipt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var http = FeedbackUploadClient.CreateClient((IPEndPoint)listener.LocalEndpoint);
        var client = new FeedbackUploadClient(http, UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint);
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, "abcdef"u8.ToArray(), timeout.Token);
            using var files = new FeedbackUploadSources();
            var draft = await files.OpenAsync(new() { ["message"] = "example" }, [path], new HashSet<string>(), null, timeout.Token);
            string deviceId = new('b', 64);
            var upload = client.UploadAsync(draft, files, deviceId, true, new Progress<FeedbackUploadProgress>(), timeout.Token);
            var sync = await RespondAsync(listener, "POST /api/feedback/uploads", """{"offset":2,"total":6,"complete":false}""", timeout.Token);
            Assert.Equal(deviceId, sync.Headers["X-Update-Device-Id"]);
            var data = await RespondAsync(listener, "PUT /api/feedback/uploads", """{"offset":6,"total":6,"complete":false}""", timeout.Token);
            Assert.Equal("2", data.Headers["Upload-Offset"]);
            Assert.Equal("cdef", data.Body);
            Assert.False(upload.IsCompleted);
            var finish = await RespondAsync(listener, "POST /api/feedback/uploads/complete",
                """{"offset":6,"total":6,"complete":true,"feedbackId":"saved"}""", timeout.Token);
            Assert.Equal("saved", await upload);
            Assert.Equal(draft.Key, sync.Headers["X-Feedback-Upload"]);
            Assert.Equal(draft.Key, data.Headers["X-Feedback-Upload"]);
            Assert.Equal(draft.Key, finish.Headers["X-Feedback-Upload"]);
            Assert.False(data.Headers.ContainsKey("X-Update-Device-Id"));
            Assert.False(finish.Headers.ContainsKey("X-Update-Device-Id"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<(Dictionary<string, string> Headers, string Body)> RespondAsync(
        TcpListener listener, string expected, string json, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal(expected + " HTTP/1.1", await reader.ReadLineAsync(token));
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            string[] parts = line.Split(':', 2);
            headers[parts[0]] = parts[1].Trim();
        }
        Assert.Equal(UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint.Authority, headers["Host"]);
        char[] content = new char[int.Parse(headers.GetValueOrDefault("Content-Length", "0"))];
        if (content.Length > 0)
            Assert.Equal(content.Length, await reader.ReadBlockAsync(content, token));
        byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: {json.Length}\r\n\r\n{json}");
        await stream.WriteAsync(response, token);
        return (headers, new string(content));
    }
}
