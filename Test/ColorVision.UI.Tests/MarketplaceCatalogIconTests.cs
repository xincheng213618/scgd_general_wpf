using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

[Collection(nameof(MarketplaceConfig))]
public sealed class MarketplaceCatalogIconTests
{
    [Fact]
    public Task PluginDetailsAreUsableWhileTheirIconLoads() => WpfTestHost.Invoke(async () =>
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        server.Start();
        string source = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
        string originalActiveSource = MarketplaceConfig.UpdateSourceUrl;
        string[] originalSources = MarketplaceConfig.ServiceBaseUrls.ToArray();
        string firstId = "First" + Guid.NewGuid().ToString("N");
        string secondId = "Second" + Guid.NewGuid().ToString("N");
        string iconPath = $"/{firstId}.png";
        var secondPublished = new TaskCompletionSource<MarketplaceDetailContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var catalog = new MarketplaceCatalogViewModel(_ => null, context =>
        {
            if (context?.PackageName == secondId)
                secondPublished.TrySetResult(context);
        });
        MarketplaceConfig.SetServiceBaseUrls([source]);
        try
        {
            catalog.SelectedPlugin = new MarketplacePluginSummary { PluginId = firstId };
            using (TcpClient details = await AcceptRequestAsync(server, $"/api/plugins/{firstId}", timeout.Token))
            {
                string json = $$"""{"pluginId":"{{firstId}}","name":"First","readme":"First readme","changelog":"First changes","latestVersion":"2.0","iconUrl":"{{source}}{{iconPath}}"}""";
                await ReplyAsync(details, "application/json", Encoding.UTF8.GetBytes(json), timeout.Token);
            }

            using TcpClient icon = await AcceptRequestAsync(server, iconPath, timeout.Token);
            MarketplaceDetailContext first = Assert.IsType<MarketplaceDetailContext>(catalog.SelectedDetailContext);
            Assert.False(catalog.IsLoadingDetail);
            Assert.Equal("First readme", first.Readme);
            Assert.Equal("First changes", first.ChangeLog);
            Assert.True(first.InstallCommand.CanExecute(null));
            Assert.True(first.DownloadCommand.CanExecute(null));
            Assert.NotNull(Assert.IsType<BitmapImage>(first.Icon).UriSource);

            var iconApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            first.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MarketplaceDetailContext.Icon))
                    iconApplied.TrySetResult();
            };
            catalog.SelectedPlugin = new MarketplacePluginSummary { PluginId = secondId };
            using (TcpClient details = await AcceptRequestAsync(server, $"/api/plugins/{secondId}", timeout.Token))
            {
                string json = $$"""{"pluginId":"{{secondId}}","name":"Second","latestVersion":"2.0"}""";
                await ReplyAsync(details, "application/json", Encoding.UTF8.GetBytes(json), timeout.Token);
            }
            MarketplaceDetailContext second = await secondPublished.Task.WaitAsync(timeout.Token);

            // A 2-by-1 grayscale PNG keeps the image bytes independent of installed test assets.
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAAAAADRSSBWAAAAC0lEQVR4nGNg+A8AAQIBAEK+vGgAAAAASUVORK5CYII=");
            await ReplyAsync(icon, "image/png", png, timeout.Token);
            await iconApplied.Task.WaitAsync(timeout.Token);

            Assert.Null(Assert.IsType<BitmapImage>(first.Icon).UriSource);
            Assert.Same(second, catalog.SelectedDetailContext);
            Assert.NotNull(Assert.IsType<BitmapImage>(second.Icon).UriSource);
        }
        finally
        {
            MarketplaceConfig.SetServiceBaseUrls(originalSources);
            MarketplaceConfig.SetActiveServiceBaseUrl(originalActiveSource);
        }
    });

    private static async Task<TcpClient> AcceptRequestAsync(TcpListener server, string path, CancellationToken cancellationToken)
    {
        TcpClient client = await server.AcceptTcpClientAsync(cancellationToken);
        try
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, leaveOpen: true);
            Assert.StartsWith($"GET {path} ", await reader.ReadLineAsync(cancellationToken));
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken))) { }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task ReplyAsync(TcpClient client, string contentType, byte[] body, CancellationToken cancellationToken)
    {
        NetworkStream stream = client.GetStream();
        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }
}
