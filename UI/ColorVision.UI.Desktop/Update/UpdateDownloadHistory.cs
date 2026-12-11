using log4net;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace ColorVision.Update;

internal sealed record UpdateDownloadEvent(
    Guid EventId, string ComponentType, string ComponentId, string? FromVersion, string ToVersion, DateTime UpdatedAt);

internal sealed record PendingUpdateDownload(Uri Endpoint, UpdateDownloadEvent Event);

internal enum UpdateHistorySubmissionResult
{
    Accepted,
    Rejected,
    Deferred,
}

/// <summary>Queues verified update downloads and reports them independently of installation.</summary>
public static class UpdateDownloadHistory
{
    private const int BatchSize = 50;
    private const int MaxAcknowledgementBytes = 4096;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InstallGracePeriod = TimeSpan.FromMilliseconds(1250);
    private static readonly ILog Log = LogManager.GetLogger(typeof(UpdateDownloadHistory));
    private static readonly UpdateDownloadDeliveryCoordinator Deliveries = new(SendPendingAsync);
    private static readonly HttpClient SystemProxyClient = CreateClient(useProxy: true);
    private static readonly HttpClient DirectClient = CreateClient(useProxy: false);

    private static string QueueDirectory => Path.Combine(UpdateHistoryDeviceIdentity.StorageDirectory, "Installations",
        ExitUpdateHandoff.GetInstallationKey(AppContext.BaseDirectory), "PendingDownloads");

    internal static void TryFlushForRequest(Uri? requestUri)
    {
        Uri? endpoint = requestUri == null ? null : UpdateHistoryDeviceIdentity.TryGetHistoryEndpointForRequest(requestUri);
        if (endpoint != null)
            Deliveries.RequestFlush(endpoint);
    }

    public static Task RecordApplicationDownloadAsync(string sourceUrl, Version fromVersion, Version targetVersion) =>
        RecordApplicationDownloadAsync(sourceUrl, fromVersion, targetVersion, Array.Empty<string>());

    public static Task RecordApplicationDownloadAsync(string sourceUrl, Version fromVersion, Version targetVersion,
        IReadOnlyList<string> packagePaths)
    {
        return RecordAsync(UpdateHistoryDeviceIdentity.TryGetConfiguredHistoryEndpoint(sourceUrl),
            "app", "ColorVision", fromVersion, targetVersion.ToString(), packagePaths);
    }

    internal static Task RecordPluginDownloadAsync(Uri? endpoint, string id, Version? fromVersion, string targetVersion,
        string packagePath)
    {
        return RecordAsync(endpoint, "plugin", id, fromVersion, targetVersion, [packagePath]);
    }

    private static Task RecordAsync(Uri? endpoint, string type, string id, Version? fromVersion, string targetVersion,
        IReadOnlyList<string> packagePaths)
    {
        if (endpoint == null)
            return Task.CompletedTask;

        var receipt = new PendingUpdateDownload(endpoint,
            new UpdateDownloadEvent(Guid.NewGuid(), type, id, fromVersion?.ToString(), targetVersion, DateTime.UtcNow));
        return Task.Run(() =>
        {
            try
            {
                Persist(QueueDirectory, receipt);
                Deliveries.RequestFlush(endpoint, receipt.Event.EventId, packagePaths.Count == 0 ? null : packagePaths);
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to persist an update download receipt.", ex);
            }
        });
    }

    /// <summary>Gives the selected packages' existing delivery attempts one shared grace period before installation.</summary>
    public static Task WaitForPackageDeliveriesAsync(IEnumerable<string> packagePaths, CancellationToken cancellationToken = default) =>
        Deliveries.WaitForPackageDeliveriesAsync(packagePaths, InstallGracePeriod, cancellationToken);

    internal static void Persist(string directory, PendingUpdateDownload receipt)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, receipt.Event.EventId.ToString("N") + ".json");
        string temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream stream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, receipt);
                stream.Flush(flushToDisk: true);
            }
            // The event's identifier survives acknowledgement loss and concurrent delivery.
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static async Task SendPendingAsync(Uri endpoint, IReadOnlySet<Guid> currentEvents, Action<Guid> acknowledge)
    {
        if (!UpdateHistoryDeviceIdentity.IsConfiguredHistoryEndpoint(endpoint))
            return;

        string directory = QueueDirectory;
        var pending = Directory.Exists(directory) ? ReadPending(directory).Where(item => item.Receipt.Endpoint.Equals(endpoint))
            .OrderByDescending(item => currentEvents.Contains(item.Receipt.Event.EventId)).ToArray() : [];
        var installed = ReadPendingInstalls(InstalledUpdateHistory.QueueDirectory, endpoint).ToArray();
        if (pending.Length == 0 && installed.Length == 0)
            return;
        string? key = await UpdateHistoryDeviceIdentity.GetHistoryDeviceKeyAsync(endpoint).ConfigureAwait(false);
        if (key == null)
            return;

        HttpClient client = UpdateNetworkConfig.Instance.DisableSystemProxyForUpdates ? DirectClient : SystemProxyClient;
        foreach (var batch in pending.Chunk(BatchSize))
        {
            if (!UpdateHistoryDeviceIdentity.IsConfiguredHistoryEndpoint(endpoint))
                return;
            UpdateHistorySubmissionResult result = await SendBatchAsync(client, endpoint, key, Environment.MachineName, batch).ConfigureAwait(false);
            if (result == UpdateHistorySubmissionResult.Deferred)
                return;
            if (result == UpdateHistorySubmissionResult.Rejected)
                break;

            foreach (var item in batch)
                acknowledge(item.Receipt.Event.EventId);
        }

        foreach (var item in installed)
        {
            if (!UpdateHistoryDeviceIdentity.IsConfiguredHistoryEndpoint(endpoint))
                return;
            UpdateHistorySubmissionResult result = await SendInstalledAsync(client, endpoint, key, Environment.MachineName,
                item.Path, item.Receipt).ConfigureAwait(false);
            if (result == UpdateHistorySubmissionResult.Deferred)
                return;
        }
    }

    internal static async Task<UpdateHistorySubmissionResult> SendBatchAsync(HttpClient client, Uri endpoint, string key, string machineName,
        (string Path, PendingUpdateDownload Receipt)[] batch)
    {
        UpdateDownloadEvent[] events = batch.Select(item => item.Receipt.Event).ToArray();
        UpdateHistorySubmissionResult result = await PostAsync(client, endpoint, key, new { machineName, events }, events.Length).ConfigureAwait(false);
        if (result != UpdateHistorySubmissionResult.Accepted)
            return result;

        foreach (var item in batch)
            File.Delete(item.Path);
        return result;
    }

    internal static IEnumerable<(string Path, PendingUpdateDownload Receipt)> ReadPending(string directory)
    {
        foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
        {
            PendingUpdateDownload? receipt = null;
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                receipt = JsonSerializer.Deserialize<PendingUpdateDownload>(stream);
            }
            catch (FileNotFoundException) { } // Another process acknowledged the event.
            catch (JsonException ex) { Log.Warn("Unable to read a queued update download receipt.", ex); }

            if (receipt?.Event != null && receipt.Endpoint?.IsAbsoluteUri == true
                && string.Equals(Path.GetFileNameWithoutExtension(path), receipt.Event.EventId.ToString("N"), StringComparison.Ordinal))
                yield return (path, receipt);
        }
    }

    internal static async Task<UpdateHistorySubmissionResult> SendInstalledAsync(HttpClient client, Uri endpoint, string key, string machineName,
        string path, PendingInstalledUpdate receipt)
    {
        DateTime updatedAt = File.GetLastWriteTimeUtc(path);
        if (updatedAt < DateTime.UnixEpoch)
            return UpdateHistorySubmissionResult.Accepted; // Another process already acknowledged and removed this receipt.
        UpdateDownloadEvent[] components = receipt.Components.Select(component => new UpdateDownloadEvent(
            component.EventId, component.ComponentType, component.ComponentId, component.FromVersion, component.ToVersion, updatedAt)).ToArray();
        var payload = new { machineName, kind = "installed", operationId = receipt.OperationId, components };
        UpdateHistorySubmissionResult result = await PostAsync(client, endpoint, key, payload, components.Length).ConfigureAwait(false);
        if (result == UpdateHistorySubmissionResult.Accepted)
            File.Delete(path);
        return result;
    }

    private static IEnumerable<(string Path, PendingInstalledUpdate Receipt)> ReadPendingInstalls(string directory, Uri endpoint)
    {
        if (!Directory.Exists(directory))
            yield break;
        foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
        {
            PendingInstalledUpdate? receipt = null;
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                receipt = JsonSerializer.Deserialize<PendingInstalledUpdate>(stream);
            }
            catch (FileNotFoundException) { }
            catch (JsonException ex) { Log.Warn("Unable to read a queued update installation receipt.", ex); }

            if (receipt?.Endpoint?.Equals(endpoint) == true && receipt.Components is { Length: > 0 }
                && string.Equals(Path.GetFileNameWithoutExtension(path), receipt.OperationId.ToString("N"), StringComparison.Ordinal))
                yield return (path, receipt);
        }
    }

    private static async Task<UpdateHistorySubmissionResult> PostAsync<T>(HttpClient client, Uri endpoint, string key, T payload, int expectedCount)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Add("X-Update-Device-Key", key);
        using var timeout = new CancellationTokenSource(RequestTimeout);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.RequestEntityTooLarge)
            return UpdateHistorySubmissionResult.Rejected;
        bool badRequest = response.StatusCode == HttpStatusCode.BadRequest;
        if ((!badRequest && response.StatusCode != HttpStatusCode.OK) || response.Content.Headers.ContentLength > MaxAcknowledgementBytes)
            return UpdateHistorySubmissionResult.Deferred;

        using Stream body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        byte[] buffer = new byte[MaxAcknowledgementBytes + 1];
        int length = await body.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token).ConfigureAwait(false);
        if (length > MaxAcknowledgementBytes)
            return UpdateHistorySubmissionResult.Deferred;

        try
        {
            using JsonDocument acknowledgement = JsonDocument.Parse(buffer.AsMemory(0, length));
            JsonElement root = acknowledgement.RootElement;
            if (badRequest)
            {
                // Older servers recognize only downloads and reject the installed payload's missing events field.
                bool legacy = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out JsonElement error)
                    && error.ValueKind == JsonValueKind.String && error.GetString() == "events must contain between 1 and 50 entries";
                return legacy ? UpdateHistorySubmissionResult.Deferred : UpdateHistorySubmissionResult.Rejected;
            }
            bool accepted = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("accepted", out JsonElement acknowledgementCount)
                && acknowledgementCount.ValueKind == JsonValueKind.Number && acknowledgementCount.TryGetInt32(out int count)
                && count == expectedCount;
            return accepted ? UpdateHistorySubmissionResult.Accepted : UpdateHistorySubmissionResult.Deferred;
        }
        catch (JsonException)
        {
            return badRequest ? UpdateHistorySubmissionResult.Rejected : UpdateHistorySubmissionResult.Deferred;
        }
    }

    private static HttpClient CreateClient(bool useProxy) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = useProxy,
        UseCookies = false
    }) { Timeout = RequestTimeout };
}
