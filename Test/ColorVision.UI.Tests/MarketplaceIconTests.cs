using ColorVision.UI.Desktop.Marketplace;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class MarketplaceIconTests
{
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

    private static async Task ReplyAsync(TcpListener server, string status, byte[] body, CancellationToken cancellationToken)
    {
        using TcpClient client = await server.AcceptTcpClientAsync(cancellationToken);
        using NetworkStream stream = client.GetStream();
        using var request = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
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
