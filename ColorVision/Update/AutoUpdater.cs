using ColorVision.Common.MVVM;
using ColorVision.UI;
using ColorVision.UI.Desktop.Download;
using ColorVision.UI.Marketplace;
using ColorVision.UI.Plugins;
using ColorVision.UI.ServiceHost;
using log4net;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Linq;

namespace ColorVision.Update
{
    public class AutoUpdatePlan
    {
        public required Version CurrentVersion { get; init; }
        public required Version LatestVersion { get; init; }
        public required IReadOnlyList<Version> VersionsToApply { get; init; }
        public required bool IsIncremental { get; init; }
        public string? SourceUrl { get; init; }

        public Version TargetVersion => VersionsToApply.Count > 0
            ? VersionsToApply[VersionsToApply.Count - 1]
            : LatestVersion;
    }

    internal enum UpdateStartResult { DownloadFailed, NotStarted, HandedOff }

    internal enum UpdateServerCheckStatus
    {
        Success,
        NoInternetConnection,
        ServerUnavailable,
    }

    internal sealed record LatestVersionCheckResult(Version Version, UpdateServerCheckStatus Status);

    internal sealed record AutoUpdatePlanCheckResult(AutoUpdatePlan? Plan, UpdateServerCheckStatus Status);

    internal sealed record AppPackagePrefetchResult(bool IsReady, IReadOnlyList<OfflinePackageReceipt> OfflineReceipts);

    internal sealed class LatestVersionCheckRequestCache
    {
        private readonly object _lock = new();
        private string? _url;
        private Task<LatestVersionCheckResult>? _task;

        public Task<LatestVersionCheckResult> GetOrCreate(
            string url,
            Func<Task<LatestVersionCheckResult>> requestFactory,
            out bool reused)
        {
            lock (_lock)
            {
                if (_task != null
                    && !_task.IsCompleted
                    && string.Equals(_url, url, StringComparison.OrdinalIgnoreCase))
                {
                    reused = true;
                    return _task;
                }

                _url = url;
                _task = requestFactory();
                reused = false;
                return _task;
            }
        }
    }

    public class AutoUpdateConfig:ViewModelBase, IConfig
    {
        public static AutoUpdateConfig Instance  => ConfigService.Instance.GetRequiredService<AutoUpdateConfig>();

        /// <summary>
        /// 启动时检查主程序及插件更新，并允许退出时自动安装已准备的更新。
        /// </summary>
        [ConfigSetting(Order = 500, Section = ConfigSettingConstants.SectionUpdates, Description = "CheckUpdatesOnStartupDescription")]
        [DisplayName("CheckUpdatesOnStartup")]
        public bool IsAutoUpdate
        {
            get => _IsAutoUpdate;
            set
            {
                if (_IsAutoUpdate == value)
                    return;
                _IsAutoUpdate = value;
                OnPropertyChanged();
            }
        }
        private bool _IsAutoUpdate = true;

    }


    public static class AutoUpdater
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(AutoUpdater));
        private static readonly LatestVersionCheckRequestCache _latestVersionRequests = new();
        private static readonly object _latestVersionCacheLock = new();
        private static readonly TimeSpan MetadataRequestTimeout = TimeSpan.FromSeconds(4);
        private static string? _cachedLatestVersionUrl;
        private static Version? _cachedLatestVersion;
        private static string? _cachedLatestVersionETag;
        public static string UpdateUrl => BuildAppApiUrl("latest-version");

        public static Version? CurrentVersion { get => Assembly.GetExecutingAssembly().GetName().Version; }

        public static string GetReleasePackageDownloadUrl(Version version) => GetPackageDownloadUrl(version, isIncremental: false);

        internal static string GetPackageDownloadUrl(Version version, bool isIncremental, string? sourceUrl = null)
        {
            string directory = isIncremental ? "updates" : "releases";
            return BuildAppApiUrl($"{directory}/{Uri.EscapeDataString(version.ToString())}/download", sourceUrl);
        }

        public static string GetApplicationPackageCacheDirectory(bool isIncremental)
        {
            return isIncremental
                ? Environments.DirApplicationIncrementalPackageCache
                : Environments.DirApplicationFullPackageCache;
        }

        public static async Task ForceUpdate(CancellationToken cancellationToken = default)
        {
            UpdateSourceSelection source = await UpdateSourceSelector.GetUpdateSourceAsync(cancellationToken, forceRefresh: true);
            LatestVersionCheckResult latest = await GetLatestVersionFromSourceAsync(source, cancellationToken);
            if (latest.Status != UpdateServerCheckStatus.Success) return;
            await InvokeOnUiThreadAsync(() =>
            {
                StartFullUpdate(latest.Version, downloadFailedAction: null, source.Url);
            });
        }

        private static Task InvokeOnUiThreadAsync(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }

            return dispatcher.InvokeAsync(action).Task;
        }

        private static void PostToUiThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                RunUiAction(action);
                return;
            }

            dispatcher.InvokeAsync(() => RunUiAction(action));
        }

        private static void RunUiAction(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                log.Error("AutoUpdater UI action failed.", ex);
            }
        }

        public static async Task<Version> GetLatestVersionNumber(string url, bool forceRefresh, CancellationToken cancellationToken = default)
        {
            LatestVersionCheckResult result = await GetLatestVersionCheckResultAsync(url, forceRefresh, cancellationToken);
            return result.Version;
        }

        internal static Task<LatestVersionCheckResult> GetLatestVersionFromSourceAsync(UpdateSourceSelection source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return source.LatestVersion != null
                ? Task.FromResult(new LatestVersionCheckResult(source.LatestVersion, UpdateServerCheckStatus.Success))
                : GetLatestVersionCheckResultAsync(BuildAppApiUrl("latest-version", source.Url), forceRefresh: false, cancellationToken);
        }

        internal static async Task<LatestVersionCheckResult> GetLatestVersionCheckResultAsync(
            string url,
            bool forceRefresh,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                log.Warn("Failed to fetch update metadata: update service URL is empty.");
                return new LatestVersionCheckResult(new Version(), UpdateServerCheckStatus.ServerUnavailable);
            }

            Task<LatestVersionCheckResult> request = _latestVersionRequests.GetOrCreate(
                url,
                () => FetchLatestVersionCheckResultAsync(url),
                out bool reused);
            if (reused)
                log.Info($"Reusing the update metadata request already in progress for {url}.");

            return await request.WaitAsync(cancellationToken);
        }

        private static async Task<LatestVersionCheckResult> FetchLatestVersionCheckResultAsync(string url)
        {
            if (!WindowsNetworkState.CanReachUpdateService())
            {
                if (TryGetAnyCachedLatestVersion(url, out Version offlineCachedVersion))
                {
                    log.Info("Windows reports no internet connectivity; using cached update metadata.");
                    return new LatestVersionCheckResult(offlineCachedVersion, UpdateServerCheckStatus.NoInternetConnection);
                }

                log.Info("Skipped update metadata check because Windows reports no internet connectivity.");
                return new LatestVersionCheckResult(new Version(), UpdateServerCheckStatus.NoInternetConnection);
            }

            try
            {
                string? cachedETag = GetCachedLatestVersionETag(url);
                using HttpResponseMessage response = await UpdateHttpClientProvider.SendWithTransientRetryAsync(
                    () =>
                    {
                        HttpRequestMessage request = new(HttpMethod.Get, url);
                        ApplyAuthorizationHeader(request);
                        if (!string.IsNullOrWhiteSpace(cachedETag))
                            request.Headers.TryAddWithoutValidation("If-None-Match", cachedETag);
                        return request;
                    },
                    MetadataRequestTimeout,
                    CancellationToken.None);
                if (response.StatusCode == HttpStatusCode.NotModified
                    && TryGetAnyCachedLatestVersion(url, out Version notModifiedVersion))
                {
                    return new LatestVersionCheckResult(notModifiedVersion, UpdateServerCheckStatus.Success);
                }

                response.EnsureSuccessStatusCode();
                string payload = await response.Content.ReadAsStringAsync();
                if (!UpdateSourceSelector.TryParseLatestVersion(payload, out Version? latestVersion))
                {
                    log.Warn($"Invalid update version payload from {url}.");
                    Version fallbackVersion = TryGetAnyCachedLatestVersion(url, out Version invalidPayloadCachedVersion)
                        ? invalidPayloadCachedVersion
                        : new Version();
                    return new LatestVersionCheckResult(fallbackVersion, UpdateServerCheckStatus.ServerUnavailable);
                }

                SetCachedLatestVersion(url, latestVersion, response.Headers.ETag?.ToString());
                return new LatestVersionCheckResult(latestVersion, UpdateServerCheckStatus.Success);
            }
            catch (HttpRequestException ex)
            {
                return UseCachedVersionAfterFailure(url, $"Failed to fetch update metadata from {url}: {ex.GetBaseException().Message}");
            }
            catch (OperationCanceledException ex)
            {
                return UseCachedVersionAfterFailure(url, $"Timed out fetching update metadata from {url}: {ex.GetBaseException().Message}");
            }
            catch (Exception ex)
            {
                log.Error($"Unexpected failure checking update metadata from {url}.", ex);
                Version fallbackVersion = TryGetAnyCachedLatestVersion(url, out Version cachedVersion) ? cachedVersion : new Version();
                return new LatestVersionCheckResult(fallbackVersion, UpdateServerCheckStatus.ServerUnavailable);
            }
        }

        private static LatestVersionCheckResult UseCachedVersionAfterFailure(string url, string warning)
        {
            if (TryGetAnyCachedLatestVersion(url, out Version cachedVersion))
            {
                log.Warn($"{warning} Using the last successful response.");
                return new LatestVersionCheckResult(cachedVersion, UpdateServerCheckStatus.ServerUnavailable);
            }

            log.Warn(warning);
            return new LatestVersionCheckResult(new Version(), UpdateServerCheckStatus.ServerUnavailable);
        }

        private static bool TryGetAnyCachedLatestVersion(string url, out Version version)
        {
            lock (_latestVersionCacheLock)
            {
                if (_cachedLatestVersion != null
                    && string.Equals(_cachedLatestVersionUrl, url, StringComparison.OrdinalIgnoreCase))
                {
                    version = _cachedLatestVersion;
                    return true;
                }
            }

            version = new Version();
            return false;
        }

        private static string? GetCachedLatestVersionETag(string url)
        {
            lock (_latestVersionCacheLock)
            {
                return string.Equals(_cachedLatestVersionUrl, url, StringComparison.OrdinalIgnoreCase)
                    ? _cachedLatestVersionETag
                    : null;
            }
        }

        private static void SetCachedLatestVersion(string url, Version version, string? etag)
        {
            lock (_latestVersionCacheLock)
            {
                _cachedLatestVersionUrl = url;
                _cachedLatestVersion = version;
                _cachedLatestVersionETag = etag;
            }
        }

        public static async Task<AutoUpdatePlan?> GetUpdatePlanAsync(bool forceRefresh, CancellationToken cancellationToken = default)
        {
            AutoUpdatePlanCheckResult result = await GetUpdatePlanCheckResultAsync(forceRefresh, cancellationToken);
            return result.Plan;
        }

        internal static async Task<AutoUpdatePlanCheckResult> GetUpdatePlanCheckResultAsync(
            bool forceRefresh,
            CancellationToken cancellationToken = default,
            UpdateSourceSelection? source = null)
        {
            UpdateSourceSelection selected = source ?? await UpdateSourceSelector.GetUpdateSourceAsync(cancellationToken, forceRefresh);
            LatestVersionCheckResult latestVersionResult = await GetLatestVersionFromSourceAsync(selected, cancellationToken);
            Version latestVersion = latestVersionResult.Version;
            if (latestVersion == new Version())
                return new AutoUpdatePlanCheckResult(null, latestVersionResult.Status);

            Version? currentVersion = CurrentVersion;
            AutoUpdatePlan? plan = currentVersion == null ? null : BuildUpdatePlan(currentVersion, latestVersion, selected.Url);
            return new AutoUpdatePlanCheckResult(plan, latestVersionResult.Status);
        }

        internal static AutoUpdatePlan? BuildUpdatePlan(Version currentVersion, Version latestVersion, string? sourceUrl = null)
        {
            if (latestVersion <= currentVersion)
                return null;

            bool isIncrement = latestVersion.Major == currentVersion.Major
                && latestVersion.Minor == currentVersion.Minor;
            IReadOnlyList<Version> versionsToApply = isIncrement
                ? BuildIncrementalUpdateChain(currentVersion, latestVersion)
                : new[] { latestVersion };
            if (isIncrement && sourceUrl != null && MarketplaceConfig.IsFolderSource(sourceUrl)
                && versionsToApply.Any(version => !HasOfflinePackage(version, isIncremental: true, sourceUrl))
                && HasOfflinePackage(latestVersion, isIncremental: false, sourceUrl))
            {
                isIncrement = false;
                versionsToApply = new[] { latestVersion };
            }

            return new AutoUpdatePlan
            {
                CurrentVersion = currentVersion,
                LatestVersion = latestVersion,
                VersionsToApply = versionsToApply,
                IsIncremental = isIncrement,
                SourceUrl = sourceUrl,
            };
        }

        private static bool HasOfflinePackage(Version version, bool isIncremental, string sourceUrl)
        {
            return OfflineUpdateFolder.TryResolveDownloadIntegrity(GetPackageDownloadUrl(version, isIncremental, sourceUrl), null,
                out string? path, out string? expectedSha256, out _) && path != null && expectedSha256 != null;
        }

        internal static AutoUpdatePlan? BuildReinstallPlan(Version currentVersion, LatestVersionCheckResult latestVersionResult, string? sourceUrl = null)
        {
            // A failed refresh may return cached metadata; it cannot establish the latest installer.
            if (latestVersionResult.Status != UpdateServerCheckStatus.Success || latestVersionResult.Version == new Version())
                return null;

            return new AutoUpdatePlan
            {
                CurrentVersion = currentVersion,
                LatestVersion = latestVersionResult.Version,
                VersionsToApply = new[] { latestVersionResult.Version },
                IsIncremental = false,
                SourceUrl = sourceUrl,
            };
        }

        public static void StartUpdatePlan(AutoUpdatePlan plan, Action? downloadFailedAction = null) =>
            _ = NotifyOnFailureAsync(StartUpdatePlanAsync(plan), downloadFailedAction);

        public static void StartFullUpdate(Version version, Action? downloadFailedAction = null) =>
            StartFullUpdate(version, downloadFailedAction, sourceUrl: null);

        internal static void StartFullUpdate(Version version, Action? downloadFailedAction, string? sourceUrl) =>
            _ = NotifyOnFailureAsync(StartFullUpdateAsync(version, sourceUrl), downloadFailedAction);

        private static async Task NotifyOnFailureAsync(Task<UpdateStartResult> update, Action? failed)
        {
            if (await update.ConfigureAwait(false) != UpdateStartResult.HandedOff && failed != null)
                PostToUiThread(failed);
        }

        internal static Task<UpdateStartResult> StartFullUpdateAsync(Version version, string? sourceUrl,
            IReadOnlyList<string>? alreadyDownloadedPackages = null) =>
            StartUpdatePlanAsync(new AutoUpdatePlan
            {
                CurrentVersion = CurrentVersion ?? version,
                LatestVersion = version,
                VersionsToApply = [version],
                IsIncremental = false,
                SourceUrl = sourceUrl,
            }, alreadyDownloadedPackages);

        internal static async Task<UpdateStartResult> StartUpdatePlanAsync(AutoUpdatePlan plan,
            IReadOnlyList<string>? alreadyDownloadedPackages = null)
        {
            try
            {
                PreparedApplicationPackages prepared = await PrepareUpdatePlanPackagesAsync(
                    plan, showDownloadWindow: true, CancellationToken.None).ConfigureAwait(false);
                IReadOnlyList<string> packagePaths = prepared.Paths;
                if (plan.IsIncremental && RequiresFullInstallerFallback(plan.VersionsToApply.Distinct().Count(), packagePaths.Count))
                {
                    log.Warn($"Incremental update chain is incomplete; falling back to the full installer for {plan.LatestVersion}.");
                    return await StartFullUpdateAsync(plan.LatestVersion, prepared.SourceUrl, alreadyDownloadedPackages).ConfigureAwait(false);
                }
                if (!plan.IsIncremental && packagePaths.Count != 1)
                {
                    log.Error($"Full installer download failed for {plan.TargetVersion}.");
                    return UpdateStartResult.DownloadFailed;
                }

                IEnumerable<string> receiptPackagePaths = alreadyDownloadedPackages == null
                    ? packagePaths : packagePaths.Concat(alreadyDownloadedPackages);
                await UpdateDownloadHistory.WaitForPackageDeliveriesAsync(receiptPackagePaths).ConfigureAwait(false);
                bool started = plan.IsIncremental
                    ? UpdateIncrementalApplications(packagePaths, prepared.SourceUrl)
                    : TryRestartApplication(packagePaths[0], showError: true);
                return started ? UpdateStartResult.HandedOff : UpdateStartResult.NotStarted;
            }
            catch (OperationCanceledException) { return UpdateStartResult.NotStarted; }
            catch (Exception ex)
            {
                log.Error("Application update download failed.", ex);
                return UpdateStartResult.DownloadFailed;
            }
        }

        private sealed record PreparedApplicationPackages(
            string SourceUrl, IReadOnlyList<string> Paths, IReadOnlyList<OfflinePackageReceipt> OfflineReceipts);

        internal static async Task<AppPackagePrefetchResult> PrefetchUpdatePlanAsync(AutoUpdatePlan plan, CancellationToken cancellationToken)
        {
            PreparedApplicationPackages prepared = await PrepareUpdatePlanPackagesAsync(plan, showDownloadWindow: false, cancellationToken).ConfigureAwait(false);
            int expectedCount = plan.IsIncremental ? plan.VersionsToApply.Distinct().Count() : 1;
            return new AppPackagePrefetchResult(prepared.Paths.Count == expectedCount, prepared.OfflineReceipts);
        }

        internal static async Task<IReadOnlyList<string>> EnsureUpdatePlanPackagesAsync(AutoUpdatePlan plan, bool showDownloadWindow, CancellationToken cancellationToken) =>
            (await PrepareUpdatePlanPackagesAsync(plan, showDownloadWindow, cancellationToken).ConfigureAwait(false)).Paths;

        private static async Task<PreparedApplicationPackages> PrepareUpdatePlanPackagesAsync(AutoUpdatePlan plan, bool showDownloadWindow, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string sourceUrl = plan.SourceUrl ?? await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken).ConfigureAwait(false);
            string downloadDirectory = GetApplicationPackageCacheDirectory(plan.IsIncremental);
            Version[] versions = plan.IsIncremental
                ? plan.VersionsToApply.Distinct().ToArray()
                : new[] { plan.TargetVersion };
            if (MarketplaceConfig.IsFolderSource(sourceUrl))
            {
                IReadOnlyList<OfflinePackageReceipt> receipts = await Task.Run(() => PrepareOfflineApplicationPackagesAsync(
                    sourceUrl, downloadDirectory, versions, plan.IsIncremental, showDownloadWindow, cancellationToken), cancellationToken).ConfigureAwait(false);
                return new PreparedApplicationPackages(sourceUrl, receipts.Select(receipt => receipt.Path).ToArray(), receipts);
            }

            List<Task<(string? Path, bool NetworkTransfer)>> downloads = new();
            foreach (Version version in versions)
            {
                string fileName = plan.IsIncremental
                    ? GetIncrementalPackageFileName(version)
                    : GetReleasePackageFileName(version);
                if (FindReadyApplicationPackagePath(downloadDirectory, fileName, plan.IsIncremental, version) != null)
                    continue;

                string canonicalPath = Path.Combine(downloadDirectory, fileName);
                _ = MoveInvalidApplicationPackageToRecovery(canonicalPath, plan.IsIncremental, version);

                string downloadUrl = GetPackageDownloadUrl(version, plan.IsIncremental, sourceUrl);
                downloads.Add(DownloadPackageAsync(downloadUrl, downloadDirectory, fileName, plan.IsIncremental, version, cancellationToken));
            }

            bool hasNetworkTransfer = false;
            if (downloads.Count > 0)
            {
                if (showDownloadWindow)
                    PostToUiThread(DownloadWindow.ShowInstance);
                var completed = await Task.WhenAll(downloads).ConfigureAwait(false);
                hasNetworkTransfer = completed.Any(item => item.NetworkTransfer);
            }

            if (plan.IsIncremental && TryGetCachedIncrementalPackagePaths(plan, out IReadOnlyList<string> packagePaths))
            {
                if (hasNetworkTransfer)
                    await UpdateDownloadHistory.RecordApplicationDownloadAsync(sourceUrl, plan.CurrentVersion, plan.TargetVersion, packagePaths).ConfigureAwait(false);
                return new PreparedApplicationPackages(sourceUrl, packagePaths, Array.Empty<OfflinePackageReceipt>());
            }

            string? installerPath = plan.IsIncremental ? null : GetCachedFullInstallerPath(plan.TargetVersion);
            if (hasNetworkTransfer && installerPath != null)
                await UpdateDownloadHistory.RecordApplicationDownloadAsync(sourceUrl, plan.CurrentVersion, plan.TargetVersion, new[] { installerPath }).ConfigureAwait(false);
            return new PreparedApplicationPackages(sourceUrl, installerPath == null ? Array.Empty<string>() : new[] { installerPath }, Array.Empty<OfflinePackageReceipt>());
        }

        private static async Task<IReadOnlyList<OfflinePackageReceipt>> PrepareOfflineApplicationPackagesAsync(
            string sourceUrl, string directory, IReadOnlyList<Version> versions, bool isIncremental, bool showDownloadWindow, CancellationToken cancellationToken)
        {
            List<(Version Version, string FileName, string Url, string Sha256)> requests = new();
            foreach (Version version in versions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string url = GetPackageDownloadUrl(version, isIncremental, sourceUrl);
                if (!OfflineUpdateFolder.TryResolveDownloadIntegrity(url, null, out _, out string? expectedSha256, out string? error) || expectedSha256 == null)
                {
                    log.Warn($"The offline update source cannot provide application package {version}: {error}");
                    return Array.Empty<OfflinePackageReceipt>();
                }
                string fileName = isIncremental ? GetIncrementalPackageFileName(version) : GetReleasePackageFileName(version);
                requests.Add((version, fileName, url, expectedSha256));
            }

            var receipts = new OfflinePackageReceipt?[requests.Count];
            List<Task> downloads = new();
            for (int i = 0; i < requests.Count; i++)
            {
                var request = requests[i];
                receipts[i] = await FindVerifiedOfflineApplicationPackageAsync(
                    directory, request.FileName, isIncremental, request.Version, request.Url, request.Sha256, cancellationToken).ConfigureAwait(false);
                if (receipts[i] != null) continue;

                _ = MoveInvalidApplicationPackageToRecovery(Path.Combine(directory, request.FileName), isIncremental, request.Version);
                if (showDownloadWindow && downloads.Count == 0)
                    PostToUiThread(DownloadWindow.ShowInstance);
                downloads.Add(DownloadAndVerifyAsync(i, request));
            }

            await Task.WhenAll(downloads).ConfigureAwait(false);
            return receipts.Any(receipt => receipt?.IsCurrent() != true)
                ? Array.Empty<OfflinePackageReceipt>() : receipts.OfType<OfflinePackageReceipt>().ToArray();

            async Task DownloadAndVerifyAsync(int index, (Version Version, string FileName, string Url, string Sha256) request)
            {
                var (path, _) = await DownloadPackageAsync(request.Url, directory, request.FileName, isIncremental,
                    request.Version, cancellationToken, request.Sha256).ConfigureAwait(false);
                if (path != null)
                    receipts[index] = await OfflineUpdateFolder.VerifyPackageAsync(request.Url, path, request.Sha256, cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task<OfflinePackageReceipt?> FindVerifiedOfflineApplicationPackageAsync(
            string directory, string fileName, bool isIncremental, Version version, string url, string sha256, CancellationToken cancellationToken)
        {
            try
            {
                foreach (string path in EnumerateApplicationPackageCandidates(directory, fileName))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsApplicationPackageFileReady(path, isIncremental, version)) continue;
                    if (await OfflineUpdateFolder.VerifyPackageAsync(url, path, sha256, cancellationToken).ConfigureAwait(false) is { } receipt)
                        return receipt;
                }
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                log.Debug($"Failed to inspect offline application update cache '{directory}': {ex.Message}");
                return null;
            }
        }

        internal static bool TryGetCachedIncrementalPackagePaths(AutoUpdatePlan plan, out IReadOnlyList<string> packagePaths)
        {
            List<string> paths = new();
            if (!plan.IsIncremental || (plan.SourceUrl != null && MarketplaceConfig.IsFolderSource(plan.SourceUrl)))
            {
                packagePaths = paths;
                return false;
            }

            string downloadDirectory = GetApplicationPackageCacheDirectory(isIncremental: true);
            foreach (Version version in plan.VersionsToApply.Distinct())
            {
                string? packagePath = FindReadyApplicationPackagePath(downloadDirectory, GetIncrementalPackageFileName(version), isIncremental: true, version);
                if (packagePath == null)
                {
                    packagePaths = Array.Empty<string>();
                    return false;
                }

                paths.Add(packagePath);
            }

            packagePaths = paths;
            return paths.Count > 0;
        }

        private static string? GetCachedFullInstallerPath(Version version)
        {
            return FindReadyApplicationPackagePath(
                GetApplicationPackageCacheDirectory(isIncremental: false),
                GetReleasePackageFileName(version),
                isIncremental: false,
                version);
        }

        internal static string? FindReadyApplicationPackagePath(string directory, string canonicalFileName, bool isIncremental, Version? expectedVersion = null)
        {
            try
            {
                return EnumerateApplicationPackageCandidates(directory, canonicalFileName)
                    .FirstOrDefault(path => IsApplicationPackageFileReady(path, isIncremental, expectedVersion));
            }
            catch (Exception ex)
            {
                log.Debug($"Failed to inspect application update cache '{directory}': {ex.Message}");
                return null;
            }
        }

        private static IEnumerable<string> EnumerateApplicationPackageCandidates(string directory, string canonicalFileName)
        {
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(canonicalFileName) || !Directory.Exists(directory))
                yield break;

            yield return Path.Combine(directory, canonicalFileName);
            string extension = Path.GetExtension(canonicalFileName);
            foreach (string path in Directory.EnumerateFiles(directory, $"*{extension}", SearchOption.TopDirectoryOnly)
                .Where(path => !Path.GetFileName(path).Equals(canonicalFileName, StringComparison.OrdinalIgnoreCase)
                    && IsApplicationPackageName(Path.GetFileName(path), canonicalFileName))
                .OrderByDescending(File.GetLastWriteTimeUtc))
            {
                yield return path;
            }
        }

        internal static bool IsApplicationPackageName(string fileName, string canonicalName) =>
            string.Equals(fileName, canonicalName, StringComparison.OrdinalIgnoreCase)
            || DownloadPathResolver.IsCollisionVariant(fileName, canonicalName)
            || (string.Equals(Path.GetExtension(fileName), Path.GetExtension(canonicalName), StringComparison.OrdinalIgnoreCase)
                && IsLegacyApplicationDownloadVariant(Path.GetFileNameWithoutExtension(fileName), Path.GetFileNameWithoutExtension(canonicalName)));

        private static bool IsLegacyApplicationDownloadVariant(string candidateStem, string canonicalStem)
        {
            if (!candidateStem.StartsWith(canonicalStem, StringComparison.OrdinalIgnoreCase))
                return false;

            string suffix = candidateStem[canonicalStem.Length..];
            if (suffix.StartsWith(" (", StringComparison.Ordinal))
                suffix = suffix[1..];

            if (suffix.Length > 2
                && suffix.StartsWith('(')
                && suffix.EndsWith(')')
                && int.TryParse(suffix.AsSpan(1, suffix.Length - 2), out _))
            {
                return true;
            }

            return suffix.Length == 15
                && suffix.StartsWith('_')
                && long.TryParse(suffix.AsSpan(1), out _);
        }

        private static async Task<(string? Path, bool NetworkTransfer)> DownloadPackageAsync(
            string url,
            string downloadDirectory,
            string fileName,
            bool isIncremental,
            Version expectedVersion,
            CancellationToken cancellationToken,
            string? expectedSha256 = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<(string? Path, bool NetworkTransfer)> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Aria2cDownloadManager manager = Aria2cDownloadManager.GetInstance();
            DownloadTask? downloadTask = null;
            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            {
                if (downloadTask != null)
                    manager.CancelDownload(downloadTask);
                completion.TrySetCanceled(cancellationToken);
            });

            downloadTask = manager.AddVerifiedDownload(url, downloadDirectory, "1:1", task =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }

                // Deleting the package task abandons this update; it must not start the full installer fallback.
                if (task.Status == DownloadStatus.Deleted)
                {
                    completion.TrySetCanceled();
                    return;
                }

                bool ready = task.Status == DownloadStatus.Completed
                    && IsApplicationPackageFileReady(task.SavePath, isIncremental, expectedVersion);
                if (!ready && task.Status == DownloadStatus.Completed)
                {
                    _ = MoveInvalidApplicationPackageToRecovery(task.SavePath, isIncremental, expectedVersion);
                }

                completion.TrySetResult(ready ? (task.SavePath, task.CompletedNetworkTransfer) : (null, false));
            }, fileName, expectedSha256);

            if (cancellationToken.IsCancellationRequested)
            {
                manager.CancelDownload(downloadTask);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return await completion.Task.ConfigureAwait(false);
        }

        internal static bool RequiresFullInstallerFallback(int expectedPackageCount, int availablePackageCount)
        {
            return availablePackageCount != expectedPackageCount;
        }

        private static bool UpdateIncrementalApplications(IReadOnlyList<string> downloadPaths, string sourceUrl)
        {
            return TryStartIncrementalApplicationUpdate(
                downloadPaths,
                pluginDownloadPaths: null,
                restartApplication: true,
                allowElevationFallback: true,
                showErrors: true,
                historySource: sourceUrl);
        }

        private static List<Version> BuildIncrementalUpdateChain(Version currentVersion, Version latestVersion)
        {
            List<Version> versions = new();

            if (latestVersion.Build != currentVersion.Build)
            {
                for (int build = currentVersion.Build + 1; build <= latestVersion.Build; build++)
                {
                    versions.Add(new Version(currentVersion.Major, currentVersion.Minor, build, 1));
                }
            }

            if (versions.Count == 0 || versions[versions.Count - 1] < latestVersion)
            {
                versions.Add(latestVersion);
            }

            return versions;
        }

        public static string GetIncrementalPackageFileName(Version version) => $"ColorVision-Update-[{version}].cvx";

        public static string GetReleasePackageFileName(Version version) => $"ColorVision-{version}.exe";

        private static void ApplyAuthorizationHeader(HttpRequestMessage request)
        {
            string authorization = DownloadFileConfig.Instance.Authorization;
            if (string.IsNullOrWhiteSpace(authorization))
                return;

            byte[] byteArray = Encoding.ASCII.GetBytes(authorization);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(byteArray));
        }

        private static string BuildAppApiUrl(string relativePath, string? sourceUrl = null)
        {
            return MarketplaceConfig.BuildUpdateApiUrl($"api/app/{relativePath.TrimStart('/')}", sourceUrl);
        }

        public static bool IsIncrementalPackageFileReady(string? filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath)
                    || !File.Exists(filePath)
                    || File.Exists(filePath + ".aria2")
                    || !string.Equals(Path.GetExtension(filePath), ".cvx", StringComparison.OrdinalIgnoreCase)
                    || new FileInfo(filePath).Length == 0)
                {
                    return false;
                }

                using ZipArchive archive = ZipFile.OpenRead(filePath);
                return archive.Entries.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsFullInstallerFileReady(string? filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath)
                    || !File.Exists(filePath)
                    || File.Exists(filePath + ".aria2")
                    || !string.Equals(Path.GetExtension(filePath), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                using FileStream stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 68)
                    return false;

                using BinaryReader reader = new(stream);
                if (reader.ReadUInt16() != 0x5A4D)
                    return false;

                stream.Position = 0x3C;
                int peHeaderOffset = reader.ReadInt32();
                if (peHeaderOffset < 64 || peHeaderOffset > stream.Length - sizeof(uint))
                    return false;

                stream.Position = peHeaderOffset;
                return reader.ReadUInt32() == 0x00004550;
            }
            catch
            {
                return false;
            }
        }

        internal static Version? GetIncrementalPackageVersion(string filePath)
        {
            string temporaryDirectory = Path.Combine(Path.GetTempPath(), $"ColorVisionPackageVersion-{Guid.NewGuid():N}");
            try
            {
                using ZipArchive archive = ZipFile.OpenRead(filePath);
                ZipArchiveEntry? executableEntry = archive.Entries.FirstOrDefault(entry =>
                    string.Equals(entry.FullName.Replace('\\', '/').TrimStart('/'), "ColorVision.exe", StringComparison.OrdinalIgnoreCase));
                if (executableEntry == null)
                    return null;

                Directory.CreateDirectory(temporaryDirectory);
                string executablePath = Path.Combine(temporaryDirectory, "ColorVision.exe");
                using (Stream source = executableEntry.Open())
                using (FileStream destination = File.Create(executablePath))
                    source.CopyTo(destination);
                return GetExecutableVersion(executablePath);
            }
            catch
            {
                return null;
            }
            finally
            {
                TryDeleteUpdateStage(temporaryDirectory);
            }
        }

        private static Version? GetExecutableVersion(string filePath)
        {
            try
            {
                FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(filePath);
                return ParseExecutableVersion(versionInfo.FileVersion) ?? ParseExecutableVersion(versionInfo.ProductVersion);
            }
            catch
            {
                return null;
            }
        }

        private static Version? ParseExecutableVersion(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string versionText = new(value.TakeWhile(character => char.IsDigit(character) || character == '.').ToArray());
            return Version.TryParse(versionText.Trim('.'), out Version? version) ? version : null;
        }

        internal static bool IsApplicationPackageFileReady(string? filePath, bool isIncremental, Version? expectedVersion = null)
        {
            bool structurallyReady = isIncremental
                ? IsIncrementalPackageFileReady(filePath)
                : IsFullInstallerFileReady(filePath);
            if (!structurallyReady || expectedVersion == null)
                return structurallyReady;

            Version? packageVersion = isIncremental
                ? GetIncrementalPackageVersion(filePath!)
                : GetExecutableVersion(filePath!);
            return packageVersion == expectedVersion;
        }

        internal static string? MoveInvalidApplicationPackageToRecovery(string? filePath, bool isIncremental, Version? expectedVersion = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath)
                    || !File.Exists(filePath)
                    || File.Exists(filePath + ".aria2")
                    || IsApplicationPackageFileReady(filePath, isIncremental, expectedVersion))
                {
                    return null;
                }

                string sourcePath = Path.GetFullPath(filePath);
                string recoveryDirectory = Path.Combine(Path.GetDirectoryName(sourcePath)!, "Recovery");
                Directory.CreateDirectory(recoveryDirectory);
                string recoveryFileName = $"{Path.GetFileNameWithoutExtension(sourcePath)}-unreadable-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}{Path.GetExtension(sourcePath)}";
                string recoveryPath = Path.Combine(recoveryDirectory, recoveryFileName);
                File.Move(sourcePath, recoveryPath);
                log.Warn($"Moved unreadable application package cache to recovery storage: {recoveryPath}");
                return recoveryPath;
            }
            catch (Exception ex)
            {
                log.Warn($"Failed to preserve unreadable application package cache '{filePath}': {ex.Message}");
                return null;
            }
        }

        public static void RestartIsIncrementApplication(IEnumerable<string> downloadPaths, IEnumerable<string>? pluginDownloadPaths)
        {
            TryStartIncrementalApplicationUpdate(
                downloadPaths,
                pluginDownloadPaths,
                restartApplication: true,
                allowElevationFallback: true,
                showErrors: true);
        }

        internal static bool TryStartIncrementalApplicationUpdate(
            IEnumerable<string> downloadPaths,
            IEnumerable<string>? pluginDownloadPaths,
            bool restartApplication,
            bool allowElevationFallback,
            bool showErrors,
            string? historySource = null,
            Version? expectedHostVersion = null)
        {
            string? tempRoot = null;
            ExitUpdateHandoffState? handoffState = null;
            string? scanProtectionId = null;
            try
            {
                List<string> applicationPackagePaths = downloadPaths?
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? new List<string>();
                List<string> pluginPackagePaths = pluginDownloadPaths?
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? new List<string>();

                if (applicationPackagePaths.Any(path => !IsIncrementalPackageFileReady(path)))
                    throw new InvalidDataException("One or more incremental application packages are incomplete or invalid.");

                if (applicationPackagePaths.Count == 0 && pluginPackagePaths.Count == 0)
                    return false;

                // 更新脚本、解包中间文件和最终待复制文件相互隔离。
                tempRoot = Path.Combine(Path.GetTempPath(), $"ColorVisionUpdate-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempRoot);
                string batchFilePath = Path.Combine(tempRoot, "update.bat");
                string programDirectory = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
                string executableName = Path.GetFileName(Environment.ProcessPath) ?? "ColorVision.exe";
                scanProtectionId = ApplicationUpdateScanProtection.TryBegin(tempRoot);

                string stageDirectory = Path.Combine(tempRoot, "ColorVision");
                Directory.CreateDirectory(stageDirectory);
                string manifestPluginStageDirectory = Path.Combine(tempRoot, "ManifestPlugins");
                string manifestPluginPackageStageDirectory = Path.Combine(tempRoot, "ManifestPluginPackages");

                foreach (string downloadPath in applicationPackagePaths)
                    ZipFile.ExtractToDirectory(downloadPath, stageDirectory, true);

                if (pluginPackagePaths.Count > 0)
                {
                    string pluginsDirectory = Path.Combine(stageDirectory, "Plugins");
                    PluginUpdater.StagePluginPackagesForUpdate(
                        pluginPackagePaths,
                        manifestPluginPackageStageDirectory,
                        pluginsDirectory,
                        Path.Combine(tempRoot, "Packages"));
                }

                // Application incremental packages contain only changed files. Build complete
                // manifest-plugin directories in an isolated transaction stage, using the installed
                // directory as the base and any full cvxp package as the final authoritative source.
                string stagedPluginsDirectory = Path.Combine(stageDirectory, "Plugins");
                string installedPluginsDirectory = Path.Combine(programDirectory, "Plugins");
                IReadOnlyList<string> manifestPluginIds = PluginUpdater.PrepareCombinedManifestPluginDirectoriesForTransaction(
                    stagedPluginsDirectory,
                    manifestPluginPackageStageDirectory,
                    installedPluginsDirectory,
                    manifestPluginStageDirectory);

                int skippedShellExtensionFiles = RemoveShellExtensionFilesFromUpdateStage(stageDirectory)
                    + RemoveShellExtensionFilesFromUpdateStage(manifestPluginStageDirectory);
                if (skippedShellExtensionFiles > 0)
                {
                    log.Info($"Skipped {skippedShellExtensionFiles} shell extension file(s) during incremental update.");
                }

                string hostAssembly = Path.Combine(stageDirectory, Path.GetFileName(typeof(AutoUpdater).Assembly.Location));
                Version? targetHost = File.Exists(hostAssembly) ? AssemblyName.GetAssemblyName(hostAssembly).Version : CurrentVersion;
                if (expectedHostVersion != null && targetHost != expectedHostVersion)
                    throw new InvalidDataException(DisplayText.Get("安装包内的主程序版本与所选版本不一致。"));
                PluginUpdater.ValidateStagedPlugins(manifestPluginStageDirectory, installedPluginsDirectory, manifestPluginIds, targetHost);

                using var operation = ApplicationUpdateOperation.Begin(onExit: !restartApplication);
                File.WriteAllText(batchFilePath, string.Empty);
                handoffState = ExitUpdateHandoff.Prepare(programDirectory, tempRoot);
                ApplicationUpdateJournal.Prepare(handoffState, CurrentVersion, targetHost, applicationPackagePaths.Count > 0,
                    manifestPluginStageDirectory, manifestPluginIds);
                Task downloadManagerStopTask = Aria2cDownloadManager.StopExistingDaemonForUpdateHandoffAsync();
                PluginUpdater.PrepareInstalledPluginBackups(installedPluginsDirectory, manifestPluginIds);

                TimeSpan? privilegeTimeout = allowElevationFallback ? null : TimeSpan.FromSeconds(3);
                string? availableServiceHostPackageDirectory = PrepareServiceHostPackage(tempRoot, programDirectory, ServiceHostProtocol.InstallDirectory);
                bool canUpdateWithoutElevation = ApplicationUpdatePrivilegeBroker.TryPrepareApplicationDirectory(
                    availableServiceHostPackageDirectory,
                    privilegeTimeout);
                if (!canUpdateWithoutElevation && !allowElevationFallback)
                {
                    log.Info("Skipped exit-time update because ColorVisionServiceHost could not prepare the application directory silently.");
                    ApplicationUpdateScanProtection.TryComplete(scanProtectionId);
                    ExitUpdateHandoff.Clear(handoffState);
                    TryDeleteUpdateStage(tempRoot);
                    return false;
                }

                ApplicationSnapshotService.Instance.CreateUpdateSnapshotIfEnabled();
                downloadManagerStopTask.GetAwaiter().GetResult();

                InstalledUpdateHistory? installed = InstalledUpdateHistory.Prepare(handoffState,
                    UpdateHistoryDeviceIdentity.TryGetConfiguredHistoryEndpoint(historySource), installedPluginsDirectory,
                    manifestPluginStageDirectory, manifestPluginIds,
                    applicationPackagePaths.Count == 0 ? null : hostAssembly,
                    CurrentVersion);
                string batchContent = CreateIncrementalUpdateBatch(
                    stageDirectory,
                    tempRoot,
                    programDirectory,
                    executableName,
                    Environment.ProcessId,
                    handoffState,
                    repairServiceHost: !canUpdateWithoutElevation && availableServiceHostPackageDirectory != null,
                    restartApplication: restartApplication,
                    scanProtectionId: scanProtectionId,
                    installed: installed);
                ExternalUpdateBatchScript.Write(batchFilePath, batchContent);

                // 设置批处理文件的启动信息
                ProcessStartInfo startInfo = new()
                {
                    FileName = batchFilePath,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = tempRoot,
                };

                if (!canUpdateWithoutElevation && allowElevationFallback)
                {
                    startInfo.Verb = "runas"; // 请求管理员权限
                }
                operation.Start(startInfo, handoffState);
                return true;
            }
            catch (Exception ex)
            {
                ApplicationUpdateScanProtection.TryComplete(scanProtectionId);
                ExitUpdateHandoff.Clear(handoffState);
                TryDeleteUpdateStage(tempRoot);
                log.Warn("Incremental application update was not started.", ex);
                if (showErrors && ex is not OperationCanceledException)
                    MessageBox.Show(ColorVision.Properties.Resources.UpdateFailed + $": {ex.Message}");
                return false;
            }
        }

        private static void TryDeleteUpdateStage(string? tempDirectory)
        {
            if (string.IsNullOrWhiteSpace(tempDirectory) || !Directory.Exists(tempDirectory))
                return;

            try
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
            catch (Exception ex)
            {
                log.Debug($"Failed to delete unused update stage '{tempDirectory}': {ex.Message}");
            }
        }

        internal static string? PrepareServiceHostPackage(string updateRoot, string programDirectory, string installedServiceDirectory)
        {
            string stageDirectory = Path.Combine(updateRoot, "ColorVision");
            string stagedHost = Path.Combine(stageDirectory, "ServiceHost");
            if (ApplicationUpdateFilePreparation.ShouldKeepNewerServiceHost(stageDirectory, programDirectory, installedServiceDirectory))
            {
                // The temporary update root is private to this handoff. Exclude the older package from
                // the app copy, the self-update request and the elevated repair fallback together.
                Directory.Move(stagedHost, Path.Combine(updateRoot, "SkippedServiceHost"));
                log.Info("Keeping the newer ColorVisionServiceHost during application update.");
                return null;
            }
            return File.Exists(Path.Combine(stagedHost, ServiceHostProtocol.ExecutableName)) ? stagedHost : null;
        }

        private static int RemoveShellExtensionFilesFromUpdateStage(string stageDirectory)
        {
            if (string.IsNullOrWhiteSpace(stageDirectory) || !Directory.Exists(stageDirectory))
                return 0;

            int removedCount = 0;
            foreach (string filePath in Directory.EnumerateFiles(stageDirectory, "ColorVision.ShellExtension*", SearchOption.AllDirectories))
            {
                FileAttributes attributes = File.GetAttributes(filePath);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(filePath, attributes & ~FileAttributes.ReadOnly);
                }

                File.Delete(filePath);
                removedCount++;
            }

            return removedCount;
        }

        private static string CreateIncrementalUpdateBatch(
            string stageDirectory,
            string cleanupDirectory,
            string programDirectory,
            string executableName,
            int originalProcessId,
            ExitUpdateHandoffState handoffState,
            bool repairServiceHost,
            bool restartApplication,
            string? scanProtectionId,
            InstalledUpdateHistory? installed = null)
        {
            string executablePath = Path.Combine(programDirectory, executableName);
            StringBuilder sb = ExternalUpdateBatchScript.Create();
            sb.AppendLine("title ColorVision Incremental Updater");
            sb.AppendLine($"set \"STAGE={ExternalUpdateBatchScript.EscapeQuotedValue(stageDirectory)}\"");
            sb.AppendLine($"set \"UPDATE_ROOT={ExternalUpdateBatchScript.EscapeQuotedValue(cleanupDirectory)}\"");
            sb.AppendLine($"set \"TARGET={ExternalUpdateBatchScript.EscapeQuotedValue(programDirectory)}\"");
            sb.AppendLine($"set \"EXE={ExternalUpdateBatchScript.EscapeQuotedValue(executableName)}\"");
            sb.AppendLine($"set \"EXEPATH={ExternalUpdateBatchScript.EscapeQuotedValue(executablePath)}\"");
            ExternalUpdateBatchScript.AppendSessionVariables(sb, originalProcessId, handoffState);
            sb.AppendLine($"set \"{ApplicationUpdateScanProtection.ProtectionIdEnvironmentVariable}={ExternalUpdateBatchScript.EscapeQuotedValue(scanProtectionId ?? string.Empty)}\"");
            sb.AppendLine($"set \"REPAIR_SERVICE_HOST={(repairServiceHost ? "1" : "0")}\"");
            sb.AppendLine($"set \"RESTART_APPLICATION={(restartApplication ? "1" : "0")}\"");
            sb.AppendLine($"set \"SERVICE_NAME={ServiceHostProtocol.ServiceName}\"");
            sb.AppendLine($"set \"SERVICE_DISPLAY_NAME={ServiceHostProtocol.DisplayName}\"");
            sb.AppendLine($"set \"SERVICE_EXE_NAME={ServiceHostProtocol.ExecutableName}\"");
            sb.AppendLine("set \"SERVICE_SOURCE=%STAGE%\\ServiceHost\"");
            sb.AppendLine("set \"SERVICE_DEST=%ProgramData%\\ColorVision\\ServiceHost\"");
            sb.AppendLine("set \"SERVICE_EXE=%SERVICE_DEST%\\%SERVICE_EXE_NAME%\"");
            sb.AppendLine("set \"SERVICE_LOG=%SERVICE_DEST%\\install.log\"");
            sb.AppendLine();
            ExternalUpdateBatchScript.AppendWaitGate(sb);
            ExternalUpdateBatchScript.AppendLog(sb, "Application update started.");
            sb.AppendLine("set \"PLUGIN_ROLLBACK_FAILED=\"");
            sb.AppendLine("call :skip_shell_extension_files");
            sb.AppendLine("if errorlevel 1 goto fail");
            sb.AppendLine();
            ApplicationUpdateJournal.AppendBegin(sb, handoffState);

            // Neither locked-DLL preparation nor a partially completed bulk copy may publish
            // the new host before its dependencies. CurrentVersion comes from ColorVision.dll.
            const string hostSuffix = ".cv-update-%UPDATE_TOKEN%.new";
            string[] hostFiles = new[] { "ColorVision.exe", "ColorVision.dll" }
                .Where(name => File.Exists(Path.Combine(stageDirectory, name))).ToArray();
            foreach (string name in hostFiles)
                sb.AppendLine($"ren \"%STAGE%\\{name}\" \"{name}{hostSuffix}\" || goto fail");

            ApplicationUpdateFilePreparation.AppendToBatch(sb);
            sb.AppendLine("call :copy_application_files");
            sb.AppendLine("if not \"%ERRORLEVEL%\"==\"0\" goto fail");
            foreach (string name in hostFiles)
                sb.AppendLine($"call :activate_host_file {name} || goto fail");

            var pluginTransaction = new StringBuilder();
            PluginUpdater.AppendPreparedManifestDirectoryTransaction(
                pluginTransaction,
                Path.Combine(cleanupDirectory, "ManifestPlugins"),
                Path.Combine(programDirectory, "Plugins"),
                failureLabel: "fail");
            if (pluginTransaction.Length > 0)
            {
                ApplicationUpdateJournal.AppendPluginSwitch(sb);
                sb.Append(pluginTransaction);
            }
            sb.AppendLine("call :repair_service_host");
            sb.AppendLine("goto success");
            sb.AppendLine();
            ExternalUpdateBatchScript.AppendWaitForOriginalProcess(sb);
            sb.AppendLine();
            sb.AppendLine(":skip_shell_extension_files");
            sb.AppendLine("for /r \"%STAGE%\" %%F in (ColorVision.ShellExtension*) do (");
            sb.AppendLine("  del /f /q \"%%F\" >nul 2>nul");
            sb.AppendLine("  if exist \"%%F\" exit /b 1");
            sb.AppendLine(")");
            sb.AppendLine("exit /b 0");
            sb.AppendLine();
            sb.AppendLine(":copy_application_files");
            sb.AppendLine("where robocopy >nul 2>nul");
            sb.AppendLine("if errorlevel 1 goto copy_application_files_xcopy");
            sb.AppendLine("set \"ROBOCOPY_LOG=%UPDATE_ROOT%\\robocopy.log\"");
            sb.AppendLine("robocopy \"%STAGE%\" \"%TARGET%\" *.* /E /IS /IT /XF ColorVision.ShellExtension* /NDL /NP /NJH /NJS /R:10 /W:1 >\"%ROBOCOPY_LOG%\" 2>&1");
            sb.AppendLine("set \"ROBOCOPY_EXIT=%ERRORLEVEL%\"");
            sb.AppendLine("if %ROBOCOPY_EXIT% LSS 0 goto copy_application_files_robocopy_failed");
            sb.AppendLine("if %ROBOCOPY_EXIT% GEQ 8 goto copy_application_files_robocopy_failed");
            sb.AppendLine("del /f /q \"%ROBOCOPY_LOG%\" >nul 2>nul");
            sb.AppendLine("exit /b 0");
            sb.AppendLine(":copy_application_files_robocopy_failed");
            sb.AppendLine("if exist \"%ROBOCOPY_LOG%\" type \"%ROBOCOPY_LOG%\" >>\"%UPDATE_LOG%\" 2>nul");
            sb.AppendLine(">>\"%UPDATE_LOG%\" echo [%date% %time%] Application file copy failed with robocopy exit code %ROBOCOPY_EXIT%.");
            sb.AppendLine("exit /b %ROBOCOPY_EXIT%");
            sb.AppendLine(":copy_application_files_xcopy");
            sb.AppendLine("xcopy /y /e /i \"%STAGE%\\*\" \"%TARGET%\\\" >nul");
            sb.AppendLine("exit /b %ERRORLEVEL%");
            sb.AppendLine();
            sb.AppendLine(":activate_host_file");
            sb.AppendLine("set \"HOST_FILE=%TARGET%\\%1\"");
            sb.AppendLine($"set \"HOST_PENDING=%TARGET%\\%1{hostSuffix}\"");
            sb.AppendLine("set /a HOST_RETRIES=10");
            sb.AppendLine(":activate_host_retry");
            sb.AppendLine("if not exist \"%HOST_PENDING%\" goto activate_host_failed");
            sb.AppendLine("if exist \"%HOST_FILE%\\\" goto activate_host_failed");
            sb.AppendLine("move /y \"%HOST_PENDING%\" \"%HOST_FILE%\" >nul 2>>\"%UPDATE_LOG%\"");
            sb.AppendLine("if not errorlevel 1 exit /b 0");
            sb.AppendLine("if %HOST_RETRIES% LEQ 0 goto compare_locked_host");
            sb.AppendLine("set /a HOST_RETRIES-=1");
            sb.AppendLine("ping -n 2 127.0.0.1 >nul");
            sb.AppendLine("goto activate_host_retry");
            // The host was renamed before DLL preparation. Keep an identical locked file here too.
            sb.AppendLine(":compare_locked_host");
            sb.AppendLine("\"%SystemRoot%\\System32\\fc.exe\" /b \"%HOST_PENDING%\" \"%HOST_FILE%\" >nul 2>nul");
            sb.AppendLine("if not \"%ERRORLEVEL%\"==\"0\" goto activate_host_failed");
            sb.AppendLine("del /f /q \"%HOST_PENDING%\" >nul 2>nul");
            sb.AppendLine("exit /b 0");
            sb.AppendLine(":activate_host_failed");
            ExternalUpdateBatchScript.AppendLog(sb, "Failed to replace %1 after application file copy.");
            sb.AppendLine("exit /b 1");
            sb.AppendLine();
            ApplicationUpdateJournal.AppendPhaseFunction(sb);
            AppendServiceHostRepairBatch(sb);
            sb.AppendLine();
            sb.AppendLine(":success");
            ApplicationUpdateJournal.AppendSuccess(sb);
            ExternalUpdateBatchScript.AppendLog(sb, "Application update completed.");
            installed?.AppendSuccess(sb);
            sb.AppendLine("call :complete_handoff");
            sb.AppendLine("call :schedule_cleanup");
            sb.AppendLine("exit /b 0");
            sb.AppendLine();
            sb.AppendLine(":fail");
            foreach (string name in hostFiles)
                sb.AppendLine($"if not exist \"%TARGET%\\{name}{hostSuffix}\\\" del /f /q \"%TARGET%\\{name}{hostSuffix}\" >nul 2>nul");
            ApplicationUpdateJournal.AppendFailure(sb);
            ExternalUpdateBatchScript.AppendLog(sb, "Application update failed.");
            sb.AppendLine("call :complete_handoff");
            sb.AppendLine("call :schedule_cleanup");
            sb.AppendLine("exit /b 1");
            sb.AppendLine();
            sb.AppendLine(":complete_handoff");
            sb.AppendLine("if \"%RESTART_APPLICATION%\"==\"1\" goto launch_after_update");
            sb.AppendLine("call :release_handoff");
            // A reopen request is consumed atomically with the marker, even for an exit-time update.
            sb.AppendLine("if \"%ERRORLEVEL%\"==\"10\" start \"\" /b \"%EXEPATH%\"");
            sb.AppendLine("exit /b 0");
            sb.AppendLine(":launch_after_update");
            ExternalUpdateBatchScript.AppendRestartAndComplete(sb, restartArguments: null);
            sb.AppendLine("exit /b 0");
            sb.AppendLine();
            ExternalUpdateBatchScript.AppendScheduleCleanup(sb);
            return sb.ToString();
        }

        private static void AppendServiceHostRepairBatch(StringBuilder sb)
        {
            sb.AppendLine(":repair_service_host");
            sb.AppendLine("if not \"%REPAIR_SERVICE_HOST%\"==\"1\" exit /b 0");
            sb.AppendLine("if not exist \"%SERVICE_SOURCE%\\%SERVICE_EXE_NAME%\" exit /b 0");
            // Another installation may have upgraded the shared service while we waited for exit or UAC.
            sb.AppendLine("if not exist \"%SERVICE_EXE%\" goto repair_service_host_begin");
            sb.AppendLine("powershell.exe -NoLogo -NoProfile -NonInteractive -Command \"$ErrorActionPreference='Stop'; "
                + "$source=(Get-Item -LiteralPath (Join-Path $env:SERVICE_SOURCE $env:SERVICE_EXE_NAME)).VersionInfo.FileVersionRaw; "
                + "$installed=(Get-Item -LiteralPath $env:SERVICE_EXE).VersionInfo.FileVersionRaw; "
                + "if ($installed -gt $source) { exit 2 }\"");
            sb.AppendLine("if errorlevel 1 exit /b 0");
            sb.AppendLine(":repair_service_host_begin");
            sb.AppendLine("if not exist \"%SERVICE_DEST%\" mkdir \"%SERVICE_DEST%\" >nul 2>nul");
            sb.AppendLine("if not exist \"%SERVICE_DEST%\" exit /b 0");
            sb.AppendLine("call :service_host_log \"Repair started.\"");
            sb.AppendLine("sc.exe stop \"%SERVICE_NAME%\" >nul 2>nul");
            sb.AppendLine("ping -n 4 127.0.0.1 >nul");
            sb.AppendLine("where robocopy >nul 2>nul");
            sb.AppendLine("if errorlevel 1 goto repair_service_host_xcopy");
            sb.AppendLine("robocopy \"%SERVICE_SOURCE%\" \"%SERVICE_DEST%\" *.* /E /IS /IT /XF install.log /NFL /NDL /NP /NJH /NJS /R:2 /W:1 >nul");
            sb.AppendLine("if errorlevel 8 goto repair_service_host_failed");
            sb.AppendLine("goto repair_service_host_configure");
            sb.AppendLine(":repair_service_host_xcopy");
            sb.AppendLine("xcopy /y /e /i \"%SERVICE_SOURCE%\\*\" \"%SERVICE_DEST%\\\" >nul");
            sb.AppendLine("if errorlevel 1 goto repair_service_host_failed");
            sb.AppendLine(":repair_service_host_configure");
            sb.AppendLine("sc.exe query \"%SERVICE_NAME%\" >nul 2>nul");
            sb.AppendLine("if errorlevel 1 goto repair_service_host_create");
            sb.AppendLine("sc.exe config \"%SERVICE_NAME%\" binPath= \"\\\"%SERVICE_EXE%\\\"\" start= auto DisplayName= \"%SERVICE_DISPLAY_NAME%\" >nul");
            sb.AppendLine("if errorlevel 1 goto repair_service_host_failed");
            sb.AppendLine("goto repair_service_host_description");
            sb.AppendLine(":repair_service_host_create");
            sb.AppendLine("sc.exe create \"%SERVICE_NAME%\" binPath= \"\\\"%SERVICE_EXE%\\\"\" start= auto DisplayName= \"%SERVICE_DISPLAY_NAME%\" >nul");
            sb.AppendLine("if errorlevel 1 goto repair_service_host_failed");
            sb.AppendLine(":repair_service_host_description");
            sb.AppendLine($"sc.exe description \"%SERVICE_NAME%\" \"{ServiceHostProtocol.Description}\" >nul 2>nul");
            sb.AppendLine("sc.exe start \"%SERVICE_NAME%\" >nul 2>nul");
            sb.AppendLine("if not errorlevel 1 goto repair_service_host_completed");
            sb.AppendLine("set \"SERVICE_ERROR=%ERRORLEVEL%\"");
            sb.AppendLine("if \"%SERVICE_ERROR%\"==\"1056\" goto repair_service_host_completed");
            sb.AppendLine("goto repair_service_host_failed");
            sb.AppendLine(":repair_service_host_completed");
            sb.AppendLine("call :service_host_log \"Repair completed.\"");
            sb.AppendLine("exit /b 0");
            sb.AppendLine(":repair_service_host_failed");
            sb.AppendLine("sc.exe start \"%SERVICE_NAME%\" >nul 2>nul");
            sb.AppendLine("call :service_host_log \"Repair failed with error %ERRORLEVEL%. The application update will continue.\"");
            sb.AppendLine("exit /b 0");
            sb.AppendLine(":service_host_log");
            sb.AppendLine(">>\"%SERVICE_LOG%\" echo [%date% %time%] %~1");
            sb.AppendLine("exit /b 0");
        }

        public static void RestartApplication(string downloadPath)
        {
            _ = TryRestartApplication(downloadPath, showError: true);
        }

        internal static bool TryRestartApplication(string downloadPath, bool showError)
        {
            ProcessStartInfo startInfo = new()
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.CurrentDirectory,
                FileName = downloadPath,
            };

            try
            {
                using var operation = ApplicationUpdateOperation.Begin();
                ApplicationSnapshotService.Instance.CreateUpdateSnapshotIfEnabled();
                operation.Start(startInfo, afterLaunch: () => StartupRegistryChecker.CompleteForRecoveryRestart());
                return true;
            }
            catch (Exception ex)
            {
                log.Warn("Full application installer was not started.", ex);
                if (showError && ex is not OperationCanceledException)
                    MessageBox.Show(ex.Message);
                return false;
            }
        }


    }
}
