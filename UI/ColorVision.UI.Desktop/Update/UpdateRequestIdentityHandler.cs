using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;
using System.Net;
using System.Net.Http;

namespace ColorVision.Update;

/// <summary>Identifies version checks to the selected service. Mirrors never receive the source's device headers.</summary>
internal sealed class UpdateRequestIdentityHandler(HttpMessageHandler normalTransport, HttpMessageHandler firstHopTransport,
    Func<Uri, Task<string?>>? resolveDeviceId = null, Action<Uri>? flushPending = null)
    : DelegatingHandler(normalTransport)
{
    private readonly HttpMessageInvoker _firstHop = new(firstHopTransport);
    private readonly Func<Uri, Task<string?>> _resolveDeviceId = resolveDeviceId ?? PrepareDeviceIdAsync;
    private readonly Action<Uri> _flushPending = flushPending ?? UpdateDownloadHistory.TryFlushForRequest;
    private static readonly HashSet<string> FirstHopOnlyHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Update-Device-Id", "X-Update-Machine", "X-Client-Version", "Authorization", "Proxy-Authorization", "Host", "Cookie",
    };

    internal static bool IsVersionCheck(HttpRequestMessage request, IReadOnlyList<string> sources)
    {
        Uri? uri = request.RequestUri;
        if (uri is not { IsAbsoluteUri: true } || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return false;

        foreach (string source in sources)
        {
            if (!uri.GetLeftPart(UriPartial.Path).StartsWith(source + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            string path = uri.GetLeftPart(UriPartial.Path)[source.Length..];
            if (request.Method == HttpMethod.Post && path == "/api/plugins/batch-version-check")
                return true;
            if (request.Method != HttpMethod.Get)
                continue;
            if (path == "/api/app/latest-version")
                return true;
            string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 3 && segments[0] == "api" && segments[1] == "plugins")
                return (segments.Length == 4 && segments[3] == "latest-version")
                    || (segments.Length == 3 && uri.Query == "?view=update");
        }
        return false;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!IsVersionCheck(request, MarketplaceConfig.ServiceBaseUrls))
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        Uri uri = request.RequestUri!;
        string? deviceId = await _resolveDeviceId(uri).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (deviceId == null)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        request.Headers.TryAddWithoutValidation("X-Update-Device-Id", deviceId);
        request.Headers.TryAddWithoutValidation("X-Update-Machine", Uri.EscapeDataString(Environment.MachineName));
        request.Headers.TryAddWithoutValidation("X-Client-Version", PluginUpdateCompatibility.GetCurrentHostVersion()?.ToString());
        HttpResponseMessage response = await _firstHop.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified)
            _flushPending(uri);
        if (response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect or HttpStatusCode.MultipleChoices)
            || response.Headers.Location is not Uri location || !Uri.TryCreate(uri, location, out Uri? next)
            || next.Scheme is not ("http" or "https") || (uri.Scheme == "https" && next.Scheme == "http"))
            return response;

        // Match the platform's method change on redirect. Only the first, configured hop gets identity and credentials.
        bool switchToGet = request.Method == HttpMethod.Post && response.StatusCode is
            HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.MultipleChoices;
        response.Dispose();
        using HttpRequestMessage redirect = new(switchToGet ? HttpMethod.Get : request.Method, next)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
            Content = switchToGet ? null : request.Content,
        };
        foreach (var header in request.Headers)
        {
            if (!FirstHopOnlyHeaders.Contains(header.Key))
                redirect.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return await base.SendAsync(redirect, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _firstHop.Dispose();
        base.Dispose(disposing);
    }

    private static async Task<string?> PrepareDeviceIdAsync(Uri uri)
    {
        await UpdateHistoryDeviceIdentity.PrepareAsync(uri).ConfigureAwait(false);
        return UpdateHistoryDeviceIdentity.TryGetDeviceId(uri);
    }
}
