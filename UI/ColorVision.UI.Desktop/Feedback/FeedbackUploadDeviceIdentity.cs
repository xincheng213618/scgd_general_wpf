using ColorVision.Update;
using System.Net;
using System.Net.Http;

namespace ColorVision.UI.Desktop.Feedback;

internal static class FeedbackUploadDeviceIdentity
{
    private static readonly TimeSpan PreparationTimeout = TimeSpan.FromMilliseconds(500);

    internal static async Task<string?> TryGetAsync(Uri endpoint,
        CancellationToken cancellationToken, Func<Uri, CancellationToken, Task<string?>>? resolve = null)
    {
        if (!UpdateHistoryDeviceIdentity.IsOfficialFeedbackEndpoint(endpoint))
            return null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            resolve ??= UpdateHistoryDeviceIdentity.TryGetOfficialFeedbackDeviceIdAsync;
            string? deviceId = await resolve(endpoint, cancellationToken)
                .WaitAsync(PreparationTimeout, cancellationToken).ConfigureAwait(false);
            return deviceId is { Length: 64 } && deviceId.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f')
                ? deviceId : null;
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static HttpClient CreateClient(string? deviceId)
    {
        TimeSpan timeout = TimeSpan.FromHours(4);
        if (deviceId == null)
            return new HttpClient { Timeout = timeout };

        // The normal transport still follows redirects and receives any cookies established by the first response.
        var cookies = new CookieContainer();
        var firstHop = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = cookies };
        var redirects = new HttpClientHandler { MaxAutomaticRedirections = 49, CookieContainer = cookies };
        return new HttpClient(new FeedbackUploadTransport(deviceId, firstHop, redirects)) { Timeout = timeout };
    }
}

internal sealed class FeedbackUploadTransport(string deviceId, HttpMessageHandler firstHop, HttpMessageHandler redirects)
    : DelegatingHandler(redirects)
{
    private readonly HttpMessageInvoker _firstHop = new(firstHop);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri is not { } endpoint
            || !UpdateHistoryDeviceIdentity.IsOfficialFeedbackEndpoint(endpoint))
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        request.Headers.TryAddWithoutValidation("X-Update-Device-Id", deviceId);
        HttpResponseMessage response = await _firstHop.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.MultipleChoices or HttpStatusCode.MovedPermanently or HttpStatusCode.Found
            or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            || response.Headers.Location is not { } location || !Uri.TryCreate(endpoint, location, out Uri? destination)
            || destination.Scheme is not ("http" or "https")
            || (endpoint.Scheme == "https" && destination.Scheme == "http"))
            return response;

        bool preservePost = response.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
        response.Dispose();
        using var redirected = new HttpRequestMessage(preservePost ? HttpMethod.Post : HttpMethod.Get, destination)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
            Content = preservePost ? request.Content : null
        };
        try
        {
            return await base.SendAsync(redirected, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The original request still owns the multipart and its attachment streams.
            redirected.Content = null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _firstHop.Dispose();
        base.Dispose(disposing);
    }
}
