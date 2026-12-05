using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;
using Newtonsoft.Json;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ColorVision.UI.Tests;

[Collection(nameof(MarketplaceConfig))]
public sealed class MarketplaceCatalogPaginationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CatalogLoadsEveryPageFromTheOriginalSourceOrCancelsAsOneLoad(bool cancelSecondPage) => WpfTestHost.Invoke(async () =>
    {
        using var original = new TcpListener(IPAddress.Loopback, 0);
        using var replacement = new TcpListener(IPAddress.Loopback, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        original.Start();
        replacement.Start();

        string originalActiveSource = MarketplaceConfig.UpdateSourceUrl;
        string[] originalSources = MarketplaceConfig.ServiceBaseUrls.ToArray();
        using var catalog = new MarketplaceCatalogViewModel(_ => null, _ => { });
        MarketplaceConfig.SetServiceBaseUrls([$"http://127.0.0.1:{((IPEndPoint)original.LocalEndpoint).Port}"]);
        try
        {
            Task loading = catalog.RefreshAsync(cancellationToken: loadCancellation.Token);
            using (TcpClient firstPage = await AcceptPageRequestAsync(original, 1, timeout.Token))
            {
                MarketplaceConfig.SetServiceBaseUrls([$"http://127.0.0.1:{((IPEndPoint)replacement.LocalEndpoint).Port}"]);
                await ReplyAsync(firstPage, 1, 1, 100, timeout.Token);
            }

            using TcpClient secondPage = await AcceptPageRequestAsync(original, 2, timeout.Token);
            Assert.True(catalog.IsLoading);
            Assert.Empty(catalog.MarketplacePlugins);
            if (cancelSecondPage)
                await loadCancellation.CancelAsync();
            else
                await ReplyAsync(secondPage, 2, 101, 1, timeout.Token);

            await loading.WaitAsync(timeout.Token);

            string[] expected = cancelSecondPage ? [] : Enumerable.Range(1, 101).Select(PluginId).ToArray();
            Assert.Equal(expected, catalog.MarketplacePlugins.Select(plugin => plugin.PluginId));
            Assert.Equal(expected, catalog.PackageSuggestions);
            Assert.Equal(expected.Length, catalog.TotalCount);
            Assert.False(catalog.IsLoading);
            Assert.False(catalog.HasError);
            Assert.False(replacement.Pending());
        }
        finally
        {
            MarketplaceConfig.SetServiceBaseUrls(originalSources);
            MarketplaceConfig.SetActiveServiceBaseUrl(originalActiveSource);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task CatalogRetainsOnlyCompleteResultsFromTheSameSourceAfterTransientFailure(bool changeSource, bool disconnect) => WpfTestHost.Invoke(async () =>
    {
        using var original = new TcpListener(IPAddress.Loopback, 0);
        using var replacement = new TcpListener(IPAddress.Loopback, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        original.Start();
        replacement.Start();

        string originalActiveSource = MarketplaceConfig.UpdateSourceUrl;
        string[] originalSources = MarketplaceConfig.ServiceBaseUrls.ToArray();
        using var catalog = new MarketplaceCatalogViewModel(_ => null, _ => { });
        MarketplaceConfig.SetServiceBaseUrls([$"http://127.0.0.1:{((IPEndPoint)original.LocalEndpoint).Port}"]);
        try
        {
            Task loading = catalog.RefreshAsync(cancellationToken: timeout.Token);
            using (TcpClient firstPage = await AcceptPageRequestAsync(original, 1, timeout.Token))
                await ReplyAsync(firstPage, 1, 1, 100, timeout.Token);
            using (TcpClient secondPage = await AcceptPageRequestAsync(original, 2, timeout.Token))
                await ReplyAsync(secondPage, 2, 101, 1, timeout.Token);
            await loading.WaitAsync(timeout.Token);

            if (changeSource)
                MarketplaceConfig.SetServiceBaseUrls([$"http://127.0.0.1:{((IPEndPoint)replacement.LocalEndpoint).Port}"]);
            TcpListener refreshSource = changeSource ? replacement : original;
            Task refreshing = catalog.RefreshAsync(cancellationToken: timeout.Token);
            using (TcpClient firstPage = await AcceptPageRequestAsync(refreshSource, 1, timeout.Token))
                await ReplyAsync(firstPage, 1, 201, 100, timeout.Token);
            using (TcpClient secondPage = await AcceptPageRequestAsync(refreshSource, 2, timeout.Token))
            {
                string response = disconnect
                    ? "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\nConnection: close\r\n\r\n{"
                    : "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await secondPage.GetStream().WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
            }
            await refreshing.WaitAsync(timeout.Token);

            string[] expected = changeSource ? [] : Enumerable.Range(1, 101).Select(PluginId).ToArray();
            Assert.Equal(expected, catalog.MarketplacePlugins.Select(plugin => plugin.PluginId));
            Assert.Equal(expected, catalog.PackageSuggestions);
            Assert.Equal(expected.Length, catalog.TotalCount);
            Assert.True(catalog.HasError);
            Assert.True(catalog.IsOffline);
            Assert.Equal(changeSource, catalog.HasBlockingError);
            Assert.False(catalog.IsLoading);

            Task retrying = catalog.RefreshAsync(cancellationToken: timeout.Token);
            using (TcpClient firstPage = await AcceptPageRequestAsync(refreshSource, 1, timeout.Token))
                await ReplyAsync(firstPage, 1, 201, 100, timeout.Token);
            using (TcpClient secondPage = await AcceptPageRequestAsync(refreshSource, 2, timeout.Token))
                await ReplyAsync(secondPage, 2, 301, 1, timeout.Token);
            await retrying.WaitAsync(timeout.Token);

            string[] updated = Enumerable.Range(201, 101).Select(PluginId).ToArray();
            Assert.Equal(updated, catalog.MarketplacePlugins.Select(plugin => plugin.PluginId));
            Assert.Equal(updated, catalog.PackageSuggestions);
            Assert.Equal(updated.Length, catalog.TotalCount);
            Assert.False(catalog.HasError);
            Assert.False(catalog.IsOffline);
            Assert.False(catalog.IsLoading);
        }
        finally
        {
            MarketplaceConfig.SetServiceBaseUrls(originalSources);
            MarketplaceConfig.SetActiveServiceBaseUrl(originalActiveSource);
        }
    });

    private static string PluginId(int index) => $"Plugin{index}";

    private static async Task<TcpClient> AcceptPageRequestAsync(TcpListener source, int page, CancellationToken cancellationToken)
    {
        TcpClient client = await source.AcceptTcpClientAsync(cancellationToken);
        try
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, leaveOpen: true);
            string? request = await reader.ReadLineAsync(cancellationToken);
            Assert.StartsWith("GET /api/plugins?", request);
            Assert.Contains($"&Page={page}&PageSize=100 ", request);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken))) { }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task ReplyAsync(TcpClient client, int page, int start, int count, CancellationToken cancellationToken)
    {
        var result = new MarketplaceSearchResult
        {
            Page = page,
            PageSize = 100,
            TotalPages = 2,
            TotalCount = 101,
            Items = Enumerable.Range(start, count).Select(index => new MarketplacePluginSummary { PluginId = PluginId(index) }).ToList(),
        };
        byte[] body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(result));
        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }
}
