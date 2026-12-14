#pragma warning disable CA1872
using ColorVision.UI.Marketplace;
using ColorVision.UI.Plugins;
using ColorVision.Themes;
using ColorVision.Update;
using log4net;
using Newtonsoft.Json;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Desktop.Marketplace
{
    /// <summary>
    /// HTTP client implementation of IMarketplaceService for the Python Flask marketplace backend.
    /// Falls back to legacy file-server when the marketplace API is unavailable.
    /// </summary>
    public class MarketplaceClient : IMarketplaceService
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MarketplaceClient));
        private static readonly ConcurrentDictionary<string, Lazy<Task<ImageSource>>> _iconCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, PluginMetadataCacheEntry> _pluginMetadataCache = new(StringComparer.OrdinalIgnoreCase);
        private static long _pluginMetadataRequestSequence;
        private static readonly TimeSpan UpdateRequestTimeout = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan PluginUpdateMetadataAttemptTimeout = TimeSpan.FromSeconds(2);
        private const int MarketplaceCatalogPageSize = 100;

        private static MarketplaceClient? _instance;
        private static readonly object _locker = new();
        public static MarketplaceClient GetInstance()
        {
            lock (_locker) { return _instance ??= new MarketplaceClient(); }
        }

        private readonly SemaphoreSlim _batchVersionSemaphore = new(1, 1);
        private readonly PluginUpdateMetadataRequestCache _pluginUpdateMetadataRequests = new();
        private string? _batchVersionCacheKey;
        private Dictionary<string, string?>? _batchVersionCache;

        public MarketplaceClient()
        {
        }

        private static string BaseUrl => MarketplaceConfig.UpdateSourceUrl;

        public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
        {
            string baseUrl = await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken);
            if (string.IsNullOrEmpty(baseUrl)) return false;
            try
            {
                using var response = await UpdateHttpClientProvider.GetClient().GetAsync($"{baseUrl}/api/plugins/categories", cancellationToken);
                return response.IsSuccessStatusCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        public async Task<MarketplaceSearchResult> SearchPluginsAsync(MarketplaceSearchRequest request, CancellationToken cancellationToken = default)
        {
            string sourceUrl = await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken).ConfigureAwait(false);
            return await SearchPluginPageAsync(sourceUrl, request, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<List<MarketplacePluginSummary>> LoadCatalogAsync(string sourceUrl, CancellationToken cancellationToken)
        {
            var request = new MarketplaceSearchRequest { Page = 1, PageSize = MarketplaceCatalogPageSize };
            MarketplaceSearchResult firstPage = await SearchPluginPageAsync(sourceUrl, request, cancellationToken).ConfigureAwait(false);
            if (firstPage.Page != request.Page)
                throw new InvalidDataException("The marketplace did not return the first catalog page.");

            List<MarketplacePluginSummary> plugins = new(firstPage.Items);
            int lastPage = firstPage.TotalPages;
            while (request.Page < lastPage)
            {
                request.Page++;
                MarketplaceSearchResult page = await SearchPluginPageAsync(sourceUrl, request, cancellationToken).ConfigureAwait(false);
                if (page.Page != request.Page)
                {
                    // The server clamps the page number when entries are removed during a refresh.
                    if (page.Page == Math.Max(1, page.TotalPages) && page.Page < request.Page)
                        break;
                    throw new InvalidDataException($"The marketplace did not return catalog page {request.Page}.");
                }

                plugins.AddRange(page.Items);
                lastPage = Math.Min(lastPage, page.TotalPages);
            }

            return plugins.DistinctBy(plugin => plugin.PluginId, StringComparer.Ordinal).ToList();
        }

        private static async Task<MarketplaceSearchResult> SearchPluginPageAsync(string baseUrl, MarketplaceSearchRequest request, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(baseUrl))
                throw new InvalidOperationException("Marketplace service base URL is not configured.");

            string url = $"{baseUrl}/api/plugins?Keyword={Uri.EscapeDataString(request.Keyword ?? "")}&Category={Uri.EscapeDataString(request.Category ?? "")}&Author={Uri.EscapeDataString(request.Author ?? "")}&SortBy={Uri.EscapeDataString(request.SortBy ?? "updated")}&SortOrder={Uri.EscapeDataString(request.SortOrder ?? "desc")}&Page={request.Page}&PageSize={request.PageSize}";
            using var response = await UpdateHttpClientProvider.GetClient().GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            MarketplaceSearchResult result = JsonConvert.DeserializeObject<MarketplaceSearchResult>(json) ?? new MarketplaceSearchResult();
            foreach (MarketplacePluginSummary plugin in result.Items)
                plugin.UpdateSourceUrl = baseUrl;
            return result;
        }

        public Task<MarketplacePluginDetail?> GetPluginDetailAsync(string pluginId, CancellationToken cancellationToken = default)
        {
            return GetPluginDetailAsync(pluginId, forceRefresh: false, cancellationToken);
        }

        public async Task<MarketplacePluginDetail?> GetPluginDetailAsync(string pluginId, bool forceRefresh, CancellationToken cancellationToken = default)
        {
            string baseUrl = await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken, forceRefresh);
            return await GetPluginDetailFromSourceAsync(baseUrl, pluginId, cancellationToken);
        }

        internal async Task<MarketplacePluginDetail?> GetPluginDetailFromSourceAsync(string baseUrl, string pluginId, CancellationToken cancellationToken)
        {
            string cacheKey = $"{baseUrl}\n{pluginId}";
            long requestSequence = Interlocked.Increment(ref _pluginMetadataRequestSequence);

            try
            {
                using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(UpdateRequestTimeout);
                using var response = await UpdateHttpClientProvider.GetClient().GetAsync($"{baseUrl}/api/plugins/{Uri.EscapeDataString(pluginId)}", timeoutSource.Token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    RecordPluginNotFound(cacheKey, requestSequence);
                    return null;
                }

                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(timeoutSource.Token);
                MarketplacePluginDetail? detail = JsonConvert.DeserializeObject<MarketplacePluginDetail>(json);
                if (detail != null)
                {
                    detail.UpdateSourceUrl = baseUrl;
                    return CachePluginMetadata(cacheKey, requestSequence, detail, isUpdateMetadata: false);
                }
                return detail;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                if (GetCachedPluginMetadata(cacheKey, isUpdateMetadata: false) is { } staleDetail)
                {
                    log.Warn($"Plugin detail request timed out for {pluginId}; using the last successful response.");
                    return staleDetail;
                }

                log.Warn($"Plugin detail request timed out for {pluginId}: {ex.GetBaseException().Message}");
                return null;
            }
            catch (Exception ex)
            {
                if (GetCachedPluginMetadata(cacheKey, isUpdateMetadata: false) is { } staleDetail)
                {
                    log.Warn($"GetPluginDetailAsync failed for {pluginId}; using the last successful response: {ex.Message}");
                    return staleDetail;
                }

                log.Debug($"GetPluginDetailAsync failed for {pluginId}: {ex.Message}");
                return null;
            }
        }

        public async Task<MarketplacePluginDetail?> GetPluginUpdateMetadataAsync(
            string pluginId,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default,
            string? sourceUrl = null)
        {
            string baseUrl = sourceUrl ?? await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken, forceRefresh);

            string requestKey = $"{baseUrl}\n{pluginId}";
            Task<MarketplacePluginDetail?> request = _pluginUpdateMetadataRequests.GetOrCreate(
                requestKey,
                () => FetchPluginUpdateMetadataAsync(baseUrl, pluginId, requestKey),
                out bool reused);
            if (reused)
                log.Info($"Reusing the plugin update metadata request already in progress for {pluginId}.");

            return await request.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task<MarketplacePluginDetail?> FetchPluginUpdateMetadataAsync(string baseUrl, string pluginId, string cacheKey)
        {
            long requestSequence = Interlocked.Increment(ref _pluginMetadataRequestSequence);
            try
            {
                string url = $"{baseUrl}/api/plugins/{Uri.EscapeDataString(pluginId)}?view=update";
                using HttpResponseMessage response = await UpdateHttpClientProvider.SendWithTransientRetryAsync(
                    () => new HttpRequestMessage(HttpMethod.Get, url),
                    PluginUpdateMetadataAttemptTimeout,
                    CancellationToken.None).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    RecordPluginNotFound(cacheKey, requestSequence);
                    return null;
                }

                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                MarketplacePluginDetail? detail = JsonConvert.DeserializeObject<MarketplacePluginDetail>(json);
                if (detail != null)
                {
                    detail.UpdateSourceUrl = baseUrl;
                    return CachePluginMetadata(cacheKey, requestSequence, detail, isUpdateMetadata: true);
                }
                return detail;
            }
            catch (OperationCanceledException)
            {
                if (GetCachedPluginMetadata(cacheKey, isUpdateMetadata: true) is { } staleDetail)
                {
                    log.Warn($"Plugin update metadata request timed out for {pluginId}; using the last successful response.");
                    return staleDetail;
                }

                log.Warn($"Plugin update metadata request timed out for {pluginId} after transient retries.");
                return null;
            }
            catch (Exception ex)
            {
                if (GetCachedPluginMetadata(cacheKey, isUpdateMetadata: true) is { } staleDetail)
                {
                    log.Warn($"Plugin update metadata request failed for {pluginId}; using the last successful response: {ex.Message}");
                    return staleDetail;
                }

                log.Debug($"Plugin update metadata request failed for {pluginId}: {ex.Message}");
                return null;
            }
        }

        public async Task<string?> GetLatestVersionAsync(string pluginId, CancellationToken cancellationToken = default)
        {
            string baseUrl = await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken);
            if (string.IsNullOrEmpty(baseUrl)) return null;

            try
            {
                using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(UpdateRequestTimeout);
                using var response = await UpdateHttpClientProvider.GetClient().GetAsync($"{baseUrl}/api/plugins/{Uri.EscapeDataString(pluginId)}/latest-version", timeoutSource.Token);
                response.EnsureSuccessStatusCode();
                string version = await response.Content.ReadAsStringAsync(timeoutSource.Token);
                return version?.Trim();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.Debug($"GetLatestVersionAsync failed for {pluginId}: {ex.Message}");
                return null;
            }
        }

        public async Task<Dictionary<string, string?>> BatchVersionCheckAsync(
            IEnumerable<string> pluginIds,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default,
            string? sourceUrl = null)
        {
            string baseUrl = sourceUrl ?? await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken, forceRefresh);

            List<string> normalizedPluginIds = pluginIds
                .Where(pluginId => !string.IsNullOrWhiteSpace(pluginId))
                .Select(pluginId => pluginId.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(pluginId => pluginId, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (normalizedPluginIds.Count == 0)
                return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            string cacheKey = baseUrl + "\n" + string.Join("\n", normalizedPluginIds);
            await _batchVersionSemaphore.WaitAsync(cancellationToken);
            try
            {
                string requestJson = JsonConvert.SerializeObject(new { PluginIds = normalizedPluginIds });
                try
                {
                    using HttpResponseMessage response = await UpdateHttpClientProvider.SendWithTransientRetryAsync(
                        () => new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/plugins/batch-version-check")
                        {
                            Content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json"),
                        },
                        UpdateRequestTimeout,
                        cancellationToken);
                    response.EnsureSuccessStatusCode();
                    string json = await response.Content.ReadAsStringAsync(cancellationToken);
                    List<BatchVersionItem?> items = JsonConvert.DeserializeObject<List<BatchVersionItem?>>(json)
                        ?? throw new InvalidDataException("The plugin version check did not return a result list.");
                    // Older servers return only found versions and omit the status property on every row.
                    bool hasPerPluginStatus = items.Any(item => item?.Status != null);
                    Dictionary<string, string?> versions = new(StringComparer.OrdinalIgnoreCase);
                    foreach (BatchVersionItem? item in items)
                    {
                        if (item == null || string.IsNullOrWhiteSpace(item.PluginId))
                            throw new InvalidDataException("The plugin version check returned a row without a plugin ID.");

                        bool validStatus = item.Status switch
                        {
                            "ok" => !string.IsNullOrWhiteSpace(item.LatestVersion),
                            "missing" or "invalid" => item.LatestVersion == null,
                            _ => false,
                        };
                        if (hasPerPluginStatus && !validStatus)
                            throw new InvalidDataException($"The plugin version check returned an invalid status for {item.PluginId}.");

                        versions[item.PluginId] = item.LatestVersion;
                    }

                    if (hasPerPluginStatus && normalizedPluginIds.Any(pluginId => !versions.ContainsKey(pluginId)))
                        throw new InvalidDataException("The plugin version check did not return every requested plugin.");

                    _batchVersionCacheKey = cacheKey;
                    _batchVersionCache = versions;
                    return CloneVersions(versions);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    if (TryGetBatchVersionCache(cacheKey, out Dictionary<string, string?>? staleVersions))
                    {
                        log.Warn("Plugin batch-version request timed out; using the last successful response.");
                        return staleVersions;
                    }

                    throw new TimeoutException("Timed out fetching plugin update metadata.", ex);
                }
                catch (Exception ex)
                {
                    if (TryGetBatchVersionCache(cacheKey, out Dictionary<string, string?>? staleVersions))
                    {
                        log.Warn($"Plugin batch-version request failed; using the last successful response: {ex.Message}");
                        return staleVersions;
                    }

                    throw;
                }
            }
            finally
            {
                _batchVersionSemaphore.Release();
            }
        }

        public string GetDownloadUrl(string pluginId, string version)
        {
            return BuildDownloadUrl(BaseUrl, pluginId, version);
        }

        public static string BuildDownloadUrl(string sourceUrl, string pluginId, string version)
        {
            return $"{sourceUrl}/api/packages/{Uri.EscapeDataString(pluginId)}/{Uri.EscapeDataString(version)}";
        }

        public async Task<List<string>> GetCategoriesAsync(CancellationToken cancellationToken = default)
        {
            string baseUrl = await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken);
            if (string.IsNullOrEmpty(baseUrl)) return new List<string>();

            try
            {
                using var response = await UpdateHttpClientProvider.GetClient().GetAsync($"{baseUrl}/api/plugins/categories", cancellationToken);
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(cancellationToken);
                return JsonConvert.DeserializeObject<List<string>>(json) ?? new List<string>();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.Debug($"GetCategoriesAsync failed: {ex.Message}");
                return new List<string>();
            }
        }

        public static ImageSource GetDefaultPluginIcon() => ThemeManagerExtensions.LoadDefaultIcon();

        public static async Task<ImageSource?> GetPluginIconAsync(string? iconUrl)
        {
            if (string.IsNullOrWhiteSpace(iconUrl))
                return GetDefaultPluginIcon();

            var lazyTask = _iconCache.GetOrAdd(iconUrl, url => new Lazy<Task<ImageSource>>(() => LoadPluginIconCoreAsync(url)));

            try
            {
                return await lazyTask.Value.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _iconCache.TryRemove(new KeyValuePair<string, Lazy<Task<ImageSource>>>(iconUrl, lazyTask));
                log.Debug($"GetPluginIconAsync failed for {iconUrl}: {ex.Message}");
                return GetDefaultPluginIcon();
            }
        }

        private static async Task<ImageSource> LoadPluginIconCoreAsync(string iconUrl)
        {
            using var response = await UpdateHttpClientProvider.GetClient().GetAsync(iconUrl).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            byte[] imageBytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (imageBytes.Length == 0)
                throw new InvalidDataException("The plugin icon response was empty.");

            using var stream = new MemoryStream(imageBytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }

        // --- Hash verification helpers ---

        /// <summary>
        /// Compute SHA256 hash of a local file.
        /// </summary>
        public static string ComputeFileHash(string filePath)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            byte[] hashBytes = sha256.ComputeHash(stream);
            return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>
        /// Verify a downloaded file's SHA256 hash matches the expected hash.
        /// Returns true if hash matches or if expectedHash is null/empty (skip verification).
        /// </summary>
        public static bool VerifyFileHash(string filePath, string? expectedHash)
        {
            if (!IsDownloadedFileUsable(filePath))
                return false;

            if (string.IsNullOrEmpty(expectedHash)) return true;
            string actualHash = ComputeFileHash(filePath);
            return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsDownloadedFileUsable(string? filePath)
        {
            return PluginUpdater.IsPluginPackageFileReady(filePath);
        }

        /// <summary>
        /// Check if a file already exists at the expected download path and has the correct hash.
        /// Returns the path if file exists and matches, null otherwise.
        /// </summary>
        public static string? GetExistingFileIfValid(string downloadDir, string pluginId, string version, string? expectedHash)
        {
            string expectedFileName = $"{pluginId}-{version}.cvxp";
            string filePath = Path.Combine(downloadDir, expectedFileName);
            if (!IsDownloadedFileUsable(filePath)) return null;
            if (string.IsNullOrEmpty(expectedHash)) return filePath; // No hash to check, file exists
            return VerifyFileHash(filePath, expectedHash) ? filePath : null;
        }

        /// <summary>A shared cache filename alone is never sufficient for unattended online installation.</summary>
        public static string? GetVerifiedExitPackage(string downloadDirectory, string pluginId, string version, string? expectedHash)
        {
            if (expectedHash is not { Length: 64 } || !expectedHash.All(Uri.IsHexDigit))
                return null;
            string? path = GetExistingFileIfValid(downloadDirectory, pluginId, version, expectedHash);
            if (path == null)
                return null;

            var request = new MarketplacePackageRequest { PluginId = pluginId, Version = version };
            return MarketplacePackagePreflightReader.Read(path, request).IsValid ? path : null;
        }

        private bool TryGetBatchVersionCache(string cacheKey, out Dictionary<string, string?> versions)
        {
            if (_batchVersionCache != null
                && string.Equals(_batchVersionCacheKey, cacheKey, StringComparison.OrdinalIgnoreCase))
            {
                versions = CloneVersions(_batchVersionCache);
                return true;
            }

            versions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            return false;
        }

        private static Dictionary<string, string?> CloneVersions(Dictionary<string, string?> versions)
        {
            return new Dictionary<string, string?>(versions, StringComparer.OrdinalIgnoreCase);
        }

        private static void RecordPluginNotFound(string cacheKey, long requestSequence)
        {
            _pluginMetadataCache.AddOrUpdate(cacheKey,
                _ => PluginMetadataCacheEntry.Empty.MarkNotFound(requestSequence),
                (_, entry) => entry.MarkNotFound(requestSequence));
        }

        private static MarketplacePluginDetail? CachePluginMetadata(string cacheKey, long requestSequence, MarketplacePluginDetail detail, bool isUpdateMetadata)
        {
            var response = new CachedPluginDetail(requestSequence, detail);
            PluginMetadataCacheEntry entry = _pluginMetadataCache.AddOrUpdate(cacheKey,
                _ => PluginMetadataCacheEntry.Empty.Save(response, isUpdateMetadata),
                (_, current) => current.Save(response, isUpdateMetadata));
            return requestSequence > entry.NotFoundSequence ? detail : null;
        }

        private static MarketplacePluginDetail? GetCachedPluginMetadata(string cacheKey, bool isUpdateMetadata)
        {
            return _pluginMetadataCache.TryGetValue(cacheKey, out PluginMetadataCacheEntry? entry)
                ? (isUpdateMetadata ? entry.UpdateMetadata : entry.Detail)?.Detail
                : null;
        }

        private sealed class PluginUpdateMetadataRequestCache
        {
            private readonly object _lock = new();
            private readonly Dictionary<string, Task<MarketplacePluginDetail?>> _requests = new(StringComparer.OrdinalIgnoreCase);

            public Task<MarketplacePluginDetail?> GetOrCreate(
                string requestKey,
                Func<Task<MarketplacePluginDetail?>> requestFactory,
                out bool reused)
            {
                lock (_lock)
                {
                    if (_requests.TryGetValue(requestKey, out Task<MarketplacePluginDetail?>? request)
                        && !request.IsCompleted)
                    {
                        reused = true;
                        return request;
                    }

                    request = requestFactory();
                    _requests[requestKey] = request;
                    reused = false;
                    return request;
                }
            }
        }

        private sealed record CachedPluginDetail(long RequestSequence, MarketplacePluginDetail Detail);

        private sealed record PluginMetadataCacheEntry(long NotFoundSequence, CachedPluginDetail? Detail, CachedPluginDetail? UpdateMetadata)
        {
            public static readonly PluginMetadataCacheEntry Empty = new(0, null, null);

            // Both projections represent one plugin. Retain the 404 sequence to reject older in-flight successes.
            public PluginMetadataCacheEntry MarkNotFound(long requestSequence) => new(
                Math.Max(NotFoundSequence, requestSequence),
                Detail?.RequestSequence > requestSequence ? Detail : null,
                UpdateMetadata?.RequestSequence > requestSequence ? UpdateMetadata : null);

            public PluginMetadataCacheEntry Save(CachedPluginDetail response, bool isUpdateMetadata)
            {
                CachedPluginDetail? previousResponse = isUpdateMetadata ? UpdateMetadata : Detail;
                if (response.RequestSequence <= NotFoundSequence || response.RequestSequence <= previousResponse?.RequestSequence)
                    return this;

                return isUpdateMetadata ? this with { UpdateMetadata = response } : this with { Detail = response };
            }
        }

        private sealed class BatchVersionItem
        {
            [JsonProperty("pluginId")]
            public string PluginId { get; set; } = string.Empty;

            [JsonProperty("latestVersion")]
            public string? LatestVersion { get; set; }

            [JsonProperty("status")]
            public string? Status { get; set; }
        }

    }
}
