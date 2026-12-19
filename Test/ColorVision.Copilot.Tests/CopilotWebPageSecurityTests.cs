using System.IO;
using System.Net;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotWebPageSecurityTests
{
    [Fact]
    public void RedirectResolutionRejectsLiteralPrivateTargets()
    {
        var current = new Uri("https://example.com/start");
        var location = new Uri("http://192.168.1.1/private");

        var exception = Assert.Throws<InvalidOperationException>(
            () => CopilotWebPageToolSupport.ResolveRedirectWebPageUri(current, location));

        Assert.Contains("private", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectionGuardRejectsBlockedDnsResultBeforeConnecting()
    {
        var connectCalls = 0;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CopilotWebPageToolSupport.ConnectToAllowedWebPageHostAsync(
                new DnsEndPoint("rebind.example", 443),
                static (_, _) => Task.FromResult(new[]
                {
                    IPAddress.Parse("1.1.1.1"),
                    IPAddress.Loopback,
                }),
                (_, _) =>
                {
                    connectCalls++;
                    return ValueTask.FromResult<Stream>(new MemoryStream());
                },
                string.Empty,
                CancellationToken.None));

        Assert.Contains("private", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, connectCalls);
    }
}
