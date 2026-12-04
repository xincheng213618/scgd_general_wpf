using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;
using Newtonsoft.Json;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ColorVision.UI.Tests;

[Collection(nameof(MarketplaceConfig))]
public sealed class MarketplaceSourceIdentityTests
{
    [Fact]
    public Task SelectedRowFollowsItsCatalogSourceThroughAnOverlappingRefresh() => WpfTestHost.Invoke(async () =>
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        first.Start();
        second.Start();
        string firstUrl = SourceUrl(first);
        string secondUrl = SourceUrl(second);
        string originalActiveSource = MarketplaceConfig.UpdateSourceUrl;
        string[] originalSources = MarketplaceConfig.ServiceBaseUrls.ToArray();
        string pluginId = NewPluginId();
        var firstPublished = new TaskCompletionSource<MarketplaceDetailContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPublished = new TaskCompletionSource<MarketplaceDetailContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var catalog = new MarketplaceCatalogViewModel(_ => null, detail =>
        {
            if (detail?.Name == "First") firstPublished.TrySetResult(detail);
            if (detail?.Name == "Second") secondPublished.TrySetResult(detail);
        });

        try
        {
            MarketplaceConfig.SetServiceBaseUrls([firstUrl]);
            await RefreshAsync(first, "First", "1.0");
            MarketplacePluginSummary firstRow = Assert.Single(catalog.MarketplacePlugins);
            MarketplaceConfig.SetServiceBaseUrls([secondUrl]);
            catalog.SelectedPlugin = firstRow;
            string pluginPath = $"/api/plugins/{pluginId}";
            await ServeAsync(first, pluginPath, 200, Detail(pluginId, "First", "1.0"), timeout.Token);
            MarketplaceDetailContext firstDetail = await firstPublished.Task.WaitAsync(timeout.Token);
            Assert.Equal("1.0", Assert.Single(firstDetail.Versions).Version);
            Assert.False(second.Pending());

            catalog.SelectedPlugin = null;
            catalog.SelectedPlugin = firstRow;
            using TcpClient delayedFirst = await AcceptAsync(first, pluginPath, timeout.Token);
            await RefreshAsync(second, "Second", "2.0");
            Assert.Same(Assert.Single(catalog.MarketplacePlugins), catalog.SelectedPlugin);
            Assert.NotSame(firstRow, catalog.SelectedPlugin);
            Assert.Null(catalog.SelectedDetailContext);
            await ServeAsync(second, pluginPath, 200, Detail(pluginId, "Second", "2.0"), timeout.Token);
            MarketplaceDetailContext secondDetail = await secondPublished.Task.WaitAsync(timeout.Token);
            Assert.Equal("2.0", Assert.Single(secondDetail.Versions).Version);
            Assert.Same(secondDetail, catalog.SelectedDetailContext);
        }
        finally
        {
            MarketplaceConfig.SetServiceBaseUrls(originalSources);
            MarketplaceConfig.SetActiveServiceBaseUrl(originalActiveSource);
        }

        async Task RefreshAsync(TcpListener source, string name, string version)
        {
            string items = JsonConvert.SerializeObject(new MarketplaceSearchResult
            {
                Page = 1, TotalPages = 1, TotalCount = 1,
                Items = [new MarketplacePluginSummary { PluginId = pluginId, Name = name, LatestVersion = version }],
            });
            Task refresh = catalog.RefreshAsync(cancellationToken: timeout.Token);
            await ServeAsync(source, "/api/plugins?", 200, items, timeout.Token);
            await refresh.WaitAsync(timeout.Token);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PluginNotFoundInvalidatesBothProjectionsWithoutRevivingAnOlderRequest(bool updateReturnsNotFound)
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        first.Start();
        second.Start();
        var client = new MarketplaceClient();
        string pluginId = NewPluginId();
        string body = Detail(pluginId, "First", "1.0");

        foreach (bool update in new[] { false, true })
        {
            Assert.Equal("1.0", (await RequestAsync(first, update, 200, body))?.LatestVersion);
            Assert.Equal("1.0", (await RequestAsync(first, update, 503))?.LatestVersion);
            Assert.Equal("2.0", (await RequestAsync(second, update, 200, Detail(pluginId, "Second", "2.0")))?.LatestVersion);
        }

        bool delayedUpdate = !updateReturnsNotFound;
        Task<MarketplacePluginDetail?> delayed = Fetch(first, delayedUpdate);
        using TcpClient pending = await AcceptAsync(first, PathFor(delayedUpdate), timeout.Token);
        Assert.Null(await RequestAsync(first, updateReturnsNotFound, 404));
        await ReplyAsync(pending, 200, body, timeout.Token);
        Assert.Null(await delayed);

        foreach (bool update in new[] { false, true })
        {
            Assert.Null(await RequestAsync(first, update, 503));
            Assert.Equal("2.0", (await RequestAsync(second, update, 503))?.LatestVersion);
            Assert.Equal("3.0", (await RequestAsync(first, update, 200, Detail(pluginId, "Restored", "3.0")))?.LatestVersion);
        }

        string PathFor(bool update) => $"/api/plugins/{pluginId}{(update ? "?view=update" : "")}";

        Task<MarketplacePluginDetail?> Fetch(TcpListener source, bool update) => update
            ? client.GetPluginUpdateMetadataAsync(pluginId, cancellationToken: timeout.Token, sourceUrl: SourceUrl(source))
            : client.GetPluginDetailFromSourceAsync(SourceUrl(source), pluginId, timeout.Token);

        async Task<MarketplacePluginDetail?> RequestAsync(TcpListener source, bool update, int status, string? json = null)
        {
            Task<MarketplacePluginDetail?> request = Fetch(source, update);
            int attempts = update && status == 503 ? 3 : 1;
            for (int attempt = 0; attempt < attempts; attempt++)
                await ServeAsync(source, PathFor(update), status, json, timeout.Token);
            return await request;
        }
    }

    private static string SourceUrl(TcpListener listener) => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";

    private static string NewPluginId() => "Plugin" + Guid.NewGuid().ToString("N");

    private static string Detail(string id, string name, string version) => JsonConvert.SerializeObject(new MarketplacePluginDetail
    {
        PluginId = id, Name = name, LatestVersion = version,
        Versions = [new MarketplacePluginVersionInfo { Version = version }],
    });

    private static async Task ServeAsync(TcpListener listener, string path, int status, string? json, CancellationToken cancellationToken)
    {
        using TcpClient client = await AcceptAsync(listener, path, cancellationToken);
        await ReplyAsync(client, status, json, cancellationToken);
    }

    private static async Task<TcpClient> AcceptAsync(TcpListener listener, string path, CancellationToken cancellationToken)
    {
        TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        try
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, leaveOpen: true);
            string? request = await reader.ReadLineAsync(cancellationToken);
            Assert.StartsWith(path.EndsWith('?') ? $"GET {path}" : $"GET {path} ", request);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken))) { }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task ReplyAsync(TcpClient client, int status, string? json, CancellationToken cancellationToken)
    {
        byte[] body = Encoding.UTF8.GetBytes(json ?? string.Empty);
        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Response\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }
}
