using ColorVision.UI.Marketplace;
using ColorVision.Update;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace ColorVision.UI.Tests;

public class UpdateRequestIdentityTests
{
    [Theory]
    [InlineData("GET", "https://updates.example/site/api/app/latest-version", true)]
    [InlineData("GET", "https://updates.example/site/api/plugins/Spectrum?view=update", true)]
    [InlineData("POST", "https://updates.example/site/api/plugins/batch-version-check", true)]
    [InlineData("GET", "https://updates.example/site/api/plugins/Spectrum", false)]
    [InlineData("GET", "https://updates.example/site2/api/app/latest-version", false)]
    [InlineData("GET", "https://another.example/site/api/app/latest-version", false)]
    [InlineData("GET", "file:///C:/site/api/app/latest-version", false)]
    public void OnlyConfiguredVersionRequestsCarryIdentity(string method, string url, bool expected)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        Assert.Equal(expected, UpdateRequestIdentityHandler.IsVersionCheck(request, ["https://updates.example/site"]));
    }

    [Theory]
    [InlineData("/api/app/latest-version", HttpStatusCode.OK, true)]
    [InlineData("/api/plugins/Spectrum/latest-version", HttpStatusCode.NotModified, true)]
    [InlineData("/api/app/latest-version", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("/api/plugins/Spectrum", HttpStatusCode.OK, false)]
    public async Task PendingReceiptsWakeOnActualSuccessfulVersionRequests(string path, HttpStatusCode status, bool shouldFlush)
    {
        var uri = new Uri(MarketplaceConfig.DefaultServiceBaseUrl + path);
        var first = new TestHandler(_ => new HttpResponseMessage(status));
        var normal = new TestHandler(_ => new HttpResponseMessage(status));
        var wakeups = new List<Uri>();
        using var client = new HttpClient(new UpdateRequestIdentityHandler(normal, first,
            _ => Task.FromResult<string?>("public-test-id"), wakeups.Add));

        using var response = await client.GetAsync(uri);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(shouldFlush ? new[] { uri } : Array.Empty<Uri>(), wakeups);
    }

    [Fact]
    public async Task RedirectRetainsBatchQueryWithoutForwardingDeviceIdentityOrCredentials()
    {
        string source = MarketplaceConfig.DefaultServiceBaseUrl;
        IReadOnlyList<string> previous = MarketplaceConfig.ServiceBaseUrls;
        string previousActive = MarketplaceConfig.UpdateSourceUrl;
        MarketplaceConfig.SetServiceBaseUrls([source]);
        try
        {
            const string deviceId = "public-test-id";
            var first = new TestHandler(request =>
            {
                Assert.Equal(deviceId, Assert.Single(request.Headers.GetValues("X-Update-Device-Id")));
                Assert.True(request.Headers.Contains("X-Update-Machine"));
                Assert.True(request.Headers.Contains("X-Client-Version"));
                return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                    { Headers = { Location = new Uri("https://mirror.example/versions") } };
            });
            var mirror = new TestHandler(request =>
            {
                Assert.Equal("mirror.example", request.RequestUri!.Host);
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.NotNull(request.Content);
                Assert.False(request.Headers.Contains("X-Update-Device-Id"));
                Assert.False(request.Headers.Contains("X-Update-Machine"));
                Assert.False(request.Headers.Contains("X-Client-Version"));
                Assert.Null(request.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            using var client = new HttpClient(new UpdateRequestIdentityHandler(mirror, first, _ => Task.FromResult<string?>(deviceId)));
            using var message = new HttpRequestMessage(HttpMethod.Post, source + "/api/plugins/batch-version-check")
                { Content = new StringContent("{}") };
            message.Headers.Authorization = new AuthenticationHeaderValue("Basic", "test");
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, first.Calls);
            Assert.Equal(1, mirror.Calls);
        }
        finally
        {
            MarketplaceConfig.SetServiceBaseUrls(previous);
            MarketplaceConfig.SetActiveServiceBaseUrl(previousActive);
        }
    }

    private sealed class TestHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(send(request));
        }
    }
}
