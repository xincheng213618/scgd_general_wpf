using ColorVision.UI.Desktop.Feedback;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class FeedbackReceiptTests
{
    [Fact]
    public void NewFeedbackAndReceiptReportTheRunningApplicationVersion()
    {
        StaTest.Run(() =>
        {
            var window = new FeedbackWindow("Offline", null);
            try
            {
                string version = Assembly.GetEntryAssembly()!.GetName().Version!.ToString();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var fields = (Dictionary<string, string>)typeof(FeedbackWindow).GetMethod("CreateFields", flags)!.Invoke(window, ["Offline"])!;
                Assert.Equal(version, fields["appVersion"]);

                typeof(FeedbackWindow).GetMethod("ShowReceipt", flags)!.Invoke(window, ["offline-id", fields]);
                Assert.Contains(version, window.ReceiptDetailsText.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("""{"feedbackId":"offline-id","message":"Feedback received"}""", "offline-id")]
    [InlineData("""{"message":"Feedback received"}""", null)]
    public async Task MultipartRequiresTheServerIdentifierBeforeShowingSuccess(string receipt, string? expectedId)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/api/feedback");
        var upload = FeedbackUploadClient.SendLegacyAsync(endpoint, new() { ["message"] = "Offline" }, [], null, null, timeout.Token);

        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        int length = 0;
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } header)
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header.AsSpan("Content-Length:".Length));
        }
        await reader.ReadBlockAsync(new char[length], timeout.Token);
        var response = $"HTTP/1.1 201 Created\r\nContent-Type: application/json\r\nContent-Length: {receipt.Length}\r\nConnection: close\r\n\r\n{receipt}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);

        if (expectedId == null)
            await Assert.ThrowsAsync<InvalidDataException>(() => upload);
        else
            Assert.Equal(expectedId, await upload);
    }
}
