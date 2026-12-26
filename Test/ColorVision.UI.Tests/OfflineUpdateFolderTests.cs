using ColorVision.UI.Marketplace;
using ColorVision.Update;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.UI.Tests;

// Protects the folder layout shared by Scripts/export_offline_updates.py and the client, and its SHA-256 gate.
[Collection(nameof(MarketplaceConfig))]
public sealed class OfflineUpdateFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(OfflineUpdateFolderTests), Guid.NewGuid().ToString("N"));
    private readonly string _folder;
    private readonly Dictionary<string, string> _files = new();

    public OfflineUpdateFolderTests()
    {
        _folder = Path.Combine(_root, "离线 更新");
        WpfTestHost.Invoke(() => { });
    }

    public void Dispose()
    {
        MarketplaceConfig.SetServiceBaseUrls(new[] { MarketplaceConfig.DefaultServiceBaseUrl });
        UpdateSourceSelector.Invalidate();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Write(string relative, string content, bool listed = true)
    {
        string path = Path.Combine(_folder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(content));
        if (listed)
            _files[relative] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("404 Not Found", "{\"version\":\"9.9.9.9\"}")]
    [InlineData("200 OK", "<html>Login</html>")]
    public async Task ManualCheckSkipsInvalidPublicSourceThenReturnsToItWhenItRecovers(string initialStatus, string initialBody)
    {
        int publicRecovered = 0;
        await using var server = new VersionServer(path => path.StartsWith("/official/", StringComparison.Ordinal)
            ? Volatile.Read(ref publicRecovered) == 0 ? (initialStatus, initialBody) : ("200 OK", """{"version":"9.9.9.9"}""")
            : ("200 OK", """{"version":"9.9.9.8"}"""));
        string official = server.Url + "/official";
        string relay = server.Url + "/relay";
        MarketplaceConfig.SetServiceBaseUrls(new[] { official, relay });
        UpdateSourceSelector.Invalidate();

        AutoUpdatePlan first = Assert.IsType<AutoUpdatePlan>((await AutoUpdater.GetUpdatePlanCheckResultAsync(forceRefresh: true)).Plan);
        Assert.Equal(relay, first.SourceUrl);
        Assert.Equal(new Version(9, 9, 9, 8), first.TargetVersion);

        Volatile.Write(ref publicRecovered, 1);
        AutoUpdatePlan next = Assert.IsType<AutoUpdatePlan>((await AutoUpdater.GetUpdatePlanCheckResultAsync(forceRefresh: true)).Plan);
        Assert.Equal(official, next.SourceUrl);
        Assert.Equal(new Version(9, 9, 9, 9), next.TargetVersion);
        Assert.StartsWith(relay + "/", AutoUpdater.GetPackageDownloadUrl(first.TargetVersion, first.IsIncremental, first.SourceUrl));
    }

    private sealed class VersionServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _run;
        public string Url { get; }

        public VersionServer(Func<string, (string Status, string Body)> response)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _run = RunAsync(response);
        }

        private async Task RunAsync(Func<string, (string Status, string Body)> response)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    using NetworkStream stream = client.GetStream();
                    using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
                    string? request = await reader.ReadLineAsync(_stop.Token);
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stop.Token))) { }
                    (string status, string body) = response(request?.Split(' ')[1] ?? string.Empty);
                    if (status.Length == 0)
                        continue;
                    byte[] message = Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");
                    await stream.WriteAsync(message, _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _run; }
            finally
            {
                _listener.Stop();
                _stop.Dispose();
            }
        }
    }
}
