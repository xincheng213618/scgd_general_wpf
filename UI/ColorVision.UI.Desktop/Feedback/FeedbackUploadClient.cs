using ColorVision.Update;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace ColorVision.UI.Desktop.Feedback;

internal readonly record struct FeedbackUploadProgress(long Confirmed, long Total, double BytesPerSecond = 0, int Retry = 0)
{
    // All attachment bytes can be confirmed before the feedback itself exists.
    public int Percent => Total > 0 ? (int)Math.Min(99, 100d * Confirmed / Total) : 0;
}

internal sealed class FeedbackUploadClient(HttpClient http, Uri endpoint, FeedbackUploadStore? store = null)
{
    private const int MinChunk = 64 * 1024;
    private const int MaxChunk = 4 * 1024 * 1024;
    private const int MaxRetries = 5;

    private sealed record Receipt([property: JsonRequired] long Offset, [property: JsonRequired] long Total,
        [property: JsonRequired] bool Complete, string? FeedbackId);

    internal static HttpClient CreateClient(IPEndPoint? relay)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        if (relay != null)
        {
            // The relay forwards TCP. Keep the official URI, Host header and device identity on every request.
            handler.UseProxy = false;
            handler.ConnectTimeout = TimeSpan.FromSeconds(6);
            handler.ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(relay.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(relay, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 64 * 1024
        };
    }

    // null means an older backend rejected the initial route before receiving attachment data.
    public async Task<string?> UploadAsync(FeedbackUploadDraft draft, FeedbackUploadSources sources, string? deviceId,
        bool resuming, IProgress<FeedbackUploadProgress> progress, CancellationToken token)
    {
        var url = new Uri(endpoint.AbsoluteUri + "/uploads");
        var finishUrl = new Uri(url.AbsoluteUri + "/complete");
        byte[] manifest = draft.Manifest();
        int chunk = MinChunk;
        int chunkLimit = MaxChunk;
        byte[] buffer = new byte[chunk];
        long total = draft.Total;
        long offset = 0;
        long baseline = 0;
        int retries = 0;
        bool synchronizing = true;
        bool allowLegacy = !resuming && !draft.CompletionStarted;
        var watch = new Stopwatch();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            bool finishing = !synchronizing && offset == total;
            using var request = new HttpRequestMessage(synchronizing || finishing ? HttpMethod.Post : HttpMethod.Put,
                finishing ? finishUrl : url);
            request.Headers.Add("X-Feedback-Upload", draft.Key);
            int count = 0;
            if (synchronizing)
            {
                request.Content = new ByteArrayContent(manifest);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                if (draft.CompletionStarted)
                    request.Headers.Add("X-Feedback-Require-Existing", "1");
                if (deviceId != null && UpdateHistoryDeviceIdentity.IsOfficialFeedbackEndpoint(endpoint))
                    request.Headers.Add("X-Update-Device-Id", deviceId);
            }
            else if (finishing)
            {
                // Record the ambiguous-commit boundary before sending the final request.
                if (!draft.CompletionStarted)
                {
                    store?.Save(draft with { CompletionStarted = true });
                    draft.CompletionStarted = true;
                }
            }
            else
            {
                long position = offset;
                int index = 0;
                while (position >= draft.Files[index].Size)
                    position -= draft.Files[index++].Size;
                count = (int)Math.Min(chunk, draft.Files[index].Size - position);
                if (buffer.Length < count)
                    buffer = new byte[chunk];
                var file = sources[index];
                file.Position = position;
                await file.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                request.Headers.Add("Upload-Offset", offset.ToString(CultureInfo.InvariantCulture));
                request.Content = new ByteArrayContent(buffer, 0, count);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(finishing ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(60));
            long started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (allowLegacy && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                    return null;
                if (response.StatusCode == HttpStatusCode.Gone)
                    throw new InvalidDataException(Properties.Resources.FeedbackReceiptExpired);
                if (count > 0 && response.StatusCode == HttpStatusCode.RequestEntityTooLarge && chunk > MinChunk)
                {
                    chunk /= 2;
                    chunkLimit = chunk;
                    synchronizing = true;
                    continue;
                }
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<Receipt>(timeout.Token).ConfigureAwait(false);
                if (result == null || result.Total != total || result.Offset < 0 || result.Offset > total
                    || (result.Complete && (result.Offset != total || string.IsNullOrWhiteSpace(result.FeedbackId)))
                    || (!result.Complete && (finishing || (!synchronizing && result.Offset != offset + count))))
                    throw new InvalidDataException(Properties.Resources.FeedbackInvalidReceipt);
                if (result.Complete)
                    return result.FeedbackId;

                allowLegacy = false;
                if (synchronizing)
                {
                    baseline = result.Offset;
                    watch.Restart();
                }
                else
                {
                    var elapsed = Stopwatch.GetElapsedTime(started);
                    if (elapsed.TotalSeconds > 5)
                        chunk = Math.Max(MinChunk, chunk / 2);
                    else if (elapsed.TotalSeconds < 1 && count == chunk)
                        chunk = Math.Min(chunkLimit, chunk * 2);
                }
                if (result.Offset > offset)
                    retries = 0;
                offset = result.Offset;
                synchronizing = false;
                double speed = watch.Elapsed.TotalSeconds >= 1 ? (offset - baseline) / watch.Elapsed.TotalSeconds : 0;
                progress.Report(new(offset, total, speed));
            }
            catch (Exception ex) when (!token.IsCancellationRequested && retries < MaxRetries &&
                (ex is OperationCanceledException || ex is HttpRequestException error &&
                    (error.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
                     || (!synchronizing && error.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound))))
            {
                // A lost response might mean a committed chunk or even a published feedback.
                // Re-open with the same key before sending another byte.
                synchronizing = true;
                chunk = Math.Max(MinChunk, chunk / 2);
                progress.Report(new(offset, total, Retry: ++retries));
                await Task.Delay(TimeSpan.FromSeconds(1 << (retries - 1)), token).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<string> SendLegacyAsync(Uri endpoint, Dictionary<string, string> fields, string[] paths,
        string? deviceId, IPEndPoint? relay, CancellationToken token)
    {
        using var form = new MultipartFormDataContent();
        foreach (var field in fields)
            form.Add(new StringContent(field.Value), field.Key);
        foreach (string path in paths)
            form.Add(new StreamContent(File.OpenRead(path)), "files", Path.GetFileName(path));
        using var client = relay == null ? FeedbackUploadDeviceIdentity.CreateClient(deviceId) : CreateClient(relay);
        if (relay != null)
        {
            client.Timeout = TimeSpan.FromHours(4);
            if (deviceId != null && UpdateHistoryDeviceIdentity.IsOfficialFeedbackEndpoint(endpoint))
                client.DefaultRequestHeaders.Add("X-Update-Device-Id", deviceId);
        }
        using var response = await client.PostAsync(endpoint, form, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var receipt = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>(token).ConfigureAwait(false);
        string? feedbackId = receipt?.GetValueOrDefault("feedbackId");
        if (string.IsNullOrWhiteSpace(feedbackId))
            throw new InvalidDataException(Properties.Resources.FeedbackInvalidReceipt);
        return feedbackId;
    }
}
