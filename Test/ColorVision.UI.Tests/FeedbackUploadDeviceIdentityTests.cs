using ColorVision.UI.Desktop.Feedback;
using ColorVision.UI.Marketplace;
using ColorVision.Update;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class FeedbackUploadDeviceIdentityTests
{
    private const string IdHeader = "X-Update-Device-Id";
    private const string KeyHeader = "X-Update-Device-Key";
    private static readonly string DeviceId = new('a', 64);

    [Theory]
    [InlineData("file:///C:/offline-updates")]
    [InlineData("https://intranet.example.test")]
    public async Task OfficialFeedbackUsesTheSameOriginIdentityIndependentlyOfConfiguredUpdates(string configuredSource)
    {
        IReadOnlyList<string> previousSources = MarketplaceConfig.ServiceBaseUrls;
        string previousActive = MarketplaceConfig.UpdateSourceUrl;
        MarketplaceConfig.SetServiceBaseUrls([configuredSource]);
        try
        {
            Uri endpoint = UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint;
            Assert.Equal(MarketplaceConfig.ServiceBaseUrl + "/api/feedback", endpoint.AbsoluteUri);
            Assert.Null(UpdateHistoryDeviceIdentity.TryGetDeviceId(endpoint));

            byte[] seed = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
            string key = UpdateHistoryDeviceIdentity.DeriveKey(seed, new Uri(MarketplaceConfig.ServiceBaseUrl).GetLeftPart(UriPartial.Authority));
            string expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            string? actual = await FeedbackUploadDeviceIdentity.TryGetAsync(endpoint, CancellationToken.None, (target, _) =>
            {
                string targetKey = UpdateHistoryDeviceIdentity.DeriveKey(seed, target.GetLeftPart(UriPartial.Authority));
                return Task.FromResult<string?>(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(targetKey))));
            });

            Assert.Equal(expected, actual);
            Assert.NotEqual(key, actual);
        }
        finally
        {
            MarketplaceConfig.SetServiceBaseUrls(previousSources);
            MarketplaceConfig.SetActiveServiceBaseUrl(previousActive);
        }
    }

    public static TheoryData<Uri> OtherDestinations
    {
        get
        {
            Uri official = UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint;
            return new TheoryData<Uri>
            {
                new UriBuilder(official) { Host = "mirror.example.test" }.Uri,
                new UriBuilder(official) { Scheme = "https" }.Uri,
                new UriBuilder(official) { Port = official.Port + 1 }.Uri,
                new UriBuilder(official) { Query = "target=mirror" }.Uri,
                new UriBuilder(official) { Fragment = "fragment" }.Uri,
                new UriBuilder(official) { Path = "/other/api/feedback" }.Uri,
                new UriBuilder(official) { UserName = "unrelated" }.Uri,
                new Uri("/api/feedback", UriKind.Relative)
            };
        }
    }

    [Theory]
    [MemberData(nameof(OtherDestinations))]
    public async Task NonOfficialFeedbackAddressesDoNotResolveOrReturnAnIdentity(Uri endpoint)
    {
        int resolutions = 0;
        string? id = await FeedbackUploadDeviceIdentity.TryGetAsync(endpoint, CancellationToken.None, (_, _) =>
        {
            resolutions++;
            return Task.FromResult<string?>(DeviceId);
        });

        Assert.Null(id);
        Assert.Equal(0, resolutions);
        Assert.Null(await UpdateHistoryDeviceIdentity.TryGetOfficialFeedbackDeviceIdAsync(endpoint, CancellationToken.None));
    }

    [Fact]
    public async Task MissingInvalidOrSlowIdentityAllowsTheFeedbackToProceed()
    {
        Uri endpoint = UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint;
        Assert.Null(await FeedbackUploadDeviceIdentity.TryGetAsync(endpoint, CancellationToken.None, (_, _) =>
            Task.FromResult<string?>(DeviceId.ToUpperInvariant())));
        Assert.Null(await FeedbackUploadDeviceIdentity.TryGetAsync(endpoint, CancellationToken.None, (_, _) =>
            Task.FromException<string?>(new CryptographicException())));
        var unresolved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Null(await FeedbackUploadDeviceIdentity.TryGetAsync(endpoint, CancellationToken.None, (_, _) => unresolved.Task)
            .WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(unresolved.Task.IsCompleted);
        unresolved.SetResult(null);
    }

    [Fact]
    public async Task CancelingFeedbackAlsoCancelsWaitingForAnIdentity()
    {
        using var cancellation = new CancellationTokenSource();
        var unresolved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> resolving = FeedbackUploadDeviceIdentity.TryGetAsync(UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint,
            cancellation.Token, (_, _) => unresolved.Task);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolving);
        unresolved.SetResult(null);
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect, "/api/feedback-v2", true)]
    [InlineData(HttpStatusCode.PermanentRedirect, "https://mirror.example.test/feedback", true)]
    [InlineData(HttpStatusCode.Found, "/feedback-status", false)]
    public async Task RedirectPreservesNormalMethodHandlingAndNeverForwardsTheIdentity(
        HttpStatusCode status, string location, bool preservesMultipart)
    {
        Uri official = UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint;
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("original feedback"), "message");
        form.Add(new ByteArrayContent([1, 2, 3]), "files", "diagnostics.zip");
        var first = new TestHandler(request =>
        {
            Assert.Equal(official, request.RequestUri);
            Assert.Equal(DeviceId, Assert.Single(request.Headers.GetValues(IdHeader)));
            Assert.False(request.Headers.Contains(KeyHeader));
            Assert.Same(form, request.Content);
            Assert.DoesNotContain(form, content => content.Headers.ContentDisposition?.Name?.Trim('"') == "updateDeviceId");
            return new HttpResponseMessage(status) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };
        });
        var redirect = new TestHandler(request =>
        {
            Assert.Equal(new Uri(official, location), request.RequestUri);
            Assert.Equal(preservesMultipart ? HttpMethod.Post : HttpMethod.Get, request.Method);
            Assert.Same(preservesMultipart ? form : null, request.Content);
            Assert.False(request.Headers.Contains(IdHeader));
            Assert.False(request.Headers.Contains(KeyHeader));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });

        using var client = new HttpClient(new FeedbackUploadTransport(DeviceId, first, redirect));
        using HttpResponseMessage result = await client.PostAsync(official, form);
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, redirect.Calls);
        Assert.Collection(form,
            content => Assert.Equal("message", content.Headers.ContentDisposition?.Name?.Trim('"')),
            content => Assert.Equal("files", content.Headers.ContentDisposition?.Name?.Trim('"')));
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
