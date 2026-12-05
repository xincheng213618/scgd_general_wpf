using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;
using Newtonsoft.Json;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class MarketplaceIconTests
{
    [Fact]
    public Task DetailIconsUseTheirOwnSourceAndReuseSuccessfulDownloadsOffline() => WpfTestHost.Invoke(async () =>
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        first.Start();
        second.Start();
        var client = new MarketplaceClient();
        string pluginId = $"Plugin{Guid.NewGuid():N}";
        string detailPath = $"/api/plugins/{pluginId}";
        string iconPath = $"/plugins/{pluginId}/icon";
        string firstUrl = $"http://127.0.0.1:{((IPEndPoint)first.LocalEndpoint).Port}";
        string secondUrl = $"http://127.0.0.1:{((IPEndPoint)second.LocalEndpoint).Port}";
        byte[] png = CreateIconPng();

        MarketplaceDetailContext firstDetail = await LoadDetailAsync(first, firstUrl + "/mirror", "/mirror" + detailPath, iconPath);
        Task firstIcon = firstDetail.InitializeAsync();
        await ReplyAsync(first, "200 OK", png, timeout.Token, iconPath);
        await firstIcon.WaitAsync(timeout.Token);
        BitmapImage firstImage = Assert.IsType<BitmapImage>(firstDetail.Icon);
        Assert.Null(firstImage.UriSource);

        MarketplaceDetailContext secondDetail = await LoadDetailAsync(second, secondUrl, detailPath, iconPath);
        Task secondIcon = secondDetail.InitializeAsync();
        await ReplyAsync(second, "200 OK", png, timeout.Token, iconPath);
        await secondIcon.WaitAsync(timeout.Token);
        BitmapImage secondImage = Assert.IsType<BitmapImage>(secondDetail.Icon);
        Assert.Null(secondImage.UriSource);
        Assert.NotSame(firstImage, secondImage);

        MarketplaceDetailContext legacyDetail = await LoadDetailAsync(second, secondUrl, detailPath, firstUrl + iconPath);
        first.Stop();
        await legacyDetail.InitializeAsync().WaitAsync(timeout.Token);
        Assert.Same(firstImage, legacyDetail.Icon);

        Task<MarketplacePluginDetail?> cachedRequest = client.GetPluginDetailFromSourceAsync(firstUrl + "/mirror", pluginId, timeout.Token);
        var offlineDetail = new MarketplaceDetailContext(Assert.IsType<MarketplacePluginDetail>(await cachedRequest.WaitAsync(timeout.Token)));
        await offlineDetail.InitializeAsync().WaitAsync(timeout.Token);
        Assert.Same(firstImage, offlineDetail.Icon);

        var unsourcedDetail = new MarketplaceDetailContext(new MarketplacePluginDetail { PluginId = pluginId, IconUrl = iconPath });
        await unsourcedDetail.InitializeAsync().WaitAsync(timeout.Token);
        Assert.Equal(Assert.IsType<BitmapImage>(MarketplaceClient.GetDefaultPluginIcon()).UriSource,
            Assert.IsType<BitmapImage>(unsourcedDetail.Icon).UriSource);

        async Task<MarketplaceDetailContext> LoadDetailAsync(TcpListener server, string source, string path, string iconUrl)
        {
            var detail = new MarketplacePluginDetail { PluginId = pluginId, IconUrl = iconUrl };
            Task<MarketplacePluginDetail?> request = client.GetPluginDetailFromSourceAsync(source, pluginId, timeout.Token);
            await ReplyAsync(server, "200 OK", Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(detail)), timeout.Token, path);
            return new MarketplaceDetailContext(Assert.IsType<MarketplacePluginDetail>(await request.WaitAsync(timeout.Token)));
        }
    });

    [Theory]
    [InlineData("503 Service Unavailable", "")]
    [InlineData("200 OK", "")]
    [InlineData("200 OK", "invalid image")]
    public Task AnIconLoadFailureAllowsTheSameUrlToRecover(string status, string body) => WpfTestHost.Invoke(async () =>
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string url = $"http://127.0.0.1:{port}/{Guid.NewGuid():N}.png";

        Task<ImageSource?> initial = MarketplaceClient.GetPluginIconAsync(url);
        Task<ImageSource?> joined = MarketplaceClient.GetPluginIconAsync(url);
        await ReplyAsync(server, status, Encoding.UTF8.GetBytes(body), timeout.Token);

        Uri fallback = Assert.IsType<BitmapImage>(MarketplaceClient.GetDefaultPluginIcon()).UriSource;
        Assert.All(await Task.WhenAll(initial, joined).WaitAsync(timeout.Token),
            icon => Assert.Equal(fallback, Assert.IsType<BitmapImage>(icon).UriSource));

        Task<ImageSource?> retry = MarketplaceClient.GetPluginIconAsync(url);
        Assert.False(retry.IsCompleted);
        Task<ImageSource?> joinedRetry = MarketplaceClient.GetPluginIconAsync(url);
        await ReplyAsync(server, "200 OK", CreateIconPng(), timeout.Token);

        BitmapImage downloaded = Assert.IsType<BitmapImage>(await retry.WaitAsync(timeout.Token));
        Assert.Null(downloaded.UriSource);
        Assert.Equal(2, downloaded.PixelWidth);
        Assert.True(downloaded.IsFrozen);
        Assert.Same(downloaded, await joinedRetry.WaitAsync(timeout.Token));
        Assert.Same(downloaded, await MarketplaceClient.GetPluginIconAsync(url).WaitAsync(timeout.Token));
    });

    private static async Task ReplyAsync(TcpListener server, string status, byte[] body, CancellationToken cancellationToken, string? expectedPath = null)
    {
        using TcpClient client = await server.AcceptTcpClientAsync(cancellationToken);
        using NetworkStream stream = client.GetStream();
        using var request = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        string? requestLine = await request.ReadLineAsync(cancellationToken);
        if (expectedPath != null)
            Assert.StartsWith($"GET {expectedPath} ", requestLine);
        while (!string.IsNullOrEmpty(await request.ReadLineAsync(cancellationToken))) { }

        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }

    private static byte[] CreateIconPng()
    {
        BitmapSource bitmap = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Gray8, null, new byte[] { 0, 255 }, 2);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
