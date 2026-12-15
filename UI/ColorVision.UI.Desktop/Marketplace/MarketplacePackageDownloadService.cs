using ColorVision.Common.Utilities;
using ColorVision.UI.Desktop.Download;
using ColorVision.UI.Desktop.Properties;
using ColorVision.UI.Marketplace;
using ColorVision.UI.Plugins;
using ColorVision.Update;
using log4net;
using System.IO;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Windows;

namespace ColorVision.UI.Desktop.Marketplace
{
    public sealed class MarketplacePackageRequest
    {
        public required string PluginId { get; init; }
        public required string Version { get; init; }
        public Version? InstalledVersion { get; init; }
        public string? ExpectedHash { get; init; }
        public string? SourceUrl { get; init; }
    }

    internal sealed record MarketplacePreparedPackage(string Path, MarketplacePackageRequest Request, OfflinePackageReceipt? OfflineReceipt = null, Uri? HistoryEndpoint = null);

    public interface IMarketplacePackageClient
    {
        Task<string?> GetLatestVersionAsync(string pluginId, CancellationToken cancellationToken = default);
        Task<MarketplacePluginDetail?> GetPluginDetailAsync(string pluginId, CancellationToken cancellationToken = default);
        string GetDownloadUrl(string pluginId, string version);
        bool VerifyFileHash(string filePath, string? expectedHash);
        string? GetExistingFileIfValid(string downloadDirectory, string pluginId, string version, string? expectedHash);
    }

    public interface IMarketplacePackageDownloader
    {
        DownloadTask AddDownload(string url, string downloadDirectory, string? authorization, Action<DownloadTask> onCompleted, string fileName);
        DownloadTask AddVerifiedDownload(string url, string downloadDirectory, string? authorization, Action<DownloadTask> onCompleted, string fileName, string? expectedSha256)
            => AddDownload(url, downloadDirectory, authorization, onCompleted, fileName);
        void CancelDownload(DownloadTask task);
    }

    public interface IMarketplacePackageInstaller
    {
        void Install(string? restartArguments, params string[] packagePaths);

        void InstallFromSource(string? restartArguments, Uri? historyEndpoint, params string[] packagePaths) =>
            Install(restartArguments, packagePaths);

        // Existing adapters have no failure channel. New ones can report cancellation or a failed handoff.
        bool TryInstallFromSource(string? restartArguments, Uri? historyEndpoint, params string[] packagePaths)
        {
            InstallFromSource(restartArguments, historyEndpoint, packagePaths);
            return true;
        }
    }

    public interface IMarketplacePackageUi
    {
        string DownloadDirectory { get; }
        string? Authorization { get; }
        void ShowDownloadWindow();
        void ShowWarning(string message, string title);
        void ShowError(string message, string title);
        void OpenFolder(string? folderPath);
    }

    internal sealed class MarketplacePackageClientAdapter : IMarketplacePackageClient
    {
        private readonly MarketplaceClient _client = MarketplaceClient.GetInstance();

        public Task<string?> GetLatestVersionAsync(string pluginId, CancellationToken cancellationToken = default)
        {
            return _client.GetLatestVersionAsync(pluginId, cancellationToken);
        }

        public Task<MarketplacePluginDetail?> GetPluginDetailAsync(string pluginId, CancellationToken cancellationToken = default)
        {
            return _client.GetPluginUpdateMetadataAsync(pluginId, cancellationToken: cancellationToken);
        }

        public string GetDownloadUrl(string pluginId, string version)
        {
            return _client.GetDownloadUrl(pluginId, version);
        }

        public bool VerifyFileHash(string filePath, string? expectedHash)
        {
            return MarketplaceClient.VerifyFileHash(filePath, expectedHash);
        }

        public string? GetExistingFileIfValid(string downloadDirectory, string pluginId, string version, string? expectedHash)
        {
            return MarketplaceClient.GetExistingFileIfValid(downloadDirectory, pluginId, version, expectedHash);
        }
    }

    internal sealed class MarketplacePackageDownloaderAdapter : IMarketplacePackageDownloader
    {
        public DownloadTask AddVerifiedDownload(string url, string downloadDirectory, string? authorization, Action<DownloadTask> onCompleted, string fileName, string? expectedSha256)
        {
            return Aria2cDownloadManager.GetInstance().AddVerifiedDownload(url, downloadDirectory, authorization, onCompleted, fileName, expectedSha256);
        }

        public DownloadTask AddDownload(string url, string downloadDirectory, string? authorization, Action<DownloadTask> onCompleted, string fileName)
        {
            return Aria2cDownloadManager.GetInstance().AddDownload(url, downloadDirectory, authorization, onCompleted, fileName);
        }

        public void CancelDownload(DownloadTask task)
        {
            Aria2cDownloadManager.GetInstance().CancelDownload(task);
        }
    }

    internal sealed class MarketplacePackageInstallerAdapter : IMarketplacePackageInstaller
    {
        public void Install(string? restartArguments, params string[] packagePaths)
        {
            PluginUpdater.UpdatePluginWithRestartArguments(restartArguments, packagePaths);
        }

        public void InstallFromSource(string? restartArguments, Uri? historyEndpoint, params string[] packagePaths)
        {
            TryInstallFromSource(restartArguments, historyEndpoint, packagePaths);
        }

        public bool TryInstallFromSource(string? restartArguments, Uri? historyEndpoint, params string[] packagePaths)
        {
            bool Start() => PluginUpdater.UpdatePluginFromSource(restartArguments, historyEndpoint, packagePaths);
            var dispatcher = Application.Current?.Dispatcher;
            return dispatcher == null || dispatcher.CheckAccess() ? Start() : dispatcher.Invoke(Start);
        }
    }

    internal sealed class MarketplacePackageUiAdapter : IMarketplacePackageUi
    {
        private static readonly ILog AdapterLog = LogManager.GetLogger(typeof(MarketplacePackageUiAdapter));

        public string DownloadDirectory => Environments.DirPluginPackageCache;

        public string? Authorization => DownloadFileConfig.Instance.Authorization;

        public void ShowDownloadWindow()
        {
            RunOnUiThread(DownloadWindow.ShowInstance);
        }

        public void ShowWarning(string message, string title)
        {
            RunOnUiThread(() => MessageBox.Show(Application.Current.GetActiveWindow(), message, title, MessageBoxButton.OK, MessageBoxImage.Warning));
        }

        public void ShowError(string message, string title)
        {
            RunOnUiThread(() => MessageBox.Show(Application.Current.GetActiveWindow(), message, title, MessageBoxButton.OK, MessageBoxImage.Error));
        }

        public void OpenFolder(string? folderPath)
        {
            RunOnUiThread(() => PlatformHelper.OpenFolder(folderPath));
        }

        private static void RunOnUiThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                action();
                return;
            }

            if (dispatcher.CheckAccess())
            {
                action();
                return;
            }

            dispatcher.InvokeAsync(() => RunSafely(action, AdapterLog));
        }

        private static void RunSafely(Action action, ILog logger)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                logger.Error("Marketplace UI action failed.", ex);
            }
        }
    }

    public sealed class MarketplacePackageDownloadService
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MarketplacePackageDownloadService));
        private static readonly HttpClient LegacyHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly CompositeFormat DownloadVerificationFailedFormat = CompositeFormat.Parse(Resources.MarketplaceDownloadVerificationFailed);
        private static readonly object Locker = new();
        private static MarketplacePackageDownloadService? _instance;
        private readonly IMarketplacePackageClient _client;
        private readonly IMarketplacePackageDownloader _downloader;
        private readonly IMarketplacePackageInstaller _installer;
        private readonly IMarketplacePackageUi _ui;

        private sealed record PackageDownload(MarketplacePackageRequest Request, string Url, string? ExpectedHash, bool IsOffline)
        {
            public Uri? HistoryEndpoint { get; init; }
        }

        public static MarketplacePackageDownloadService GetInstance()
        {
            lock (Locker)
            {
                return _instance ??= new MarketplacePackageDownloadService();
            }
        }

        public MarketplacePackageDownloadService()
            : this(
                new MarketplacePackageClientAdapter(),
                new MarketplacePackageDownloaderAdapter(),
                new MarketplacePackageInstallerAdapter(),
                new MarketplacePackageUiAdapter())
        {
        }

        public MarketplacePackageDownloadService(
            IMarketplacePackageClient client,
            IMarketplacePackageDownloader downloader,
            IMarketplacePackageInstaller installer,
            IMarketplacePackageUi ui)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
            _installer = installer ?? throw new ArgumentNullException(nameof(installer));
            _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        }

        public async Task<string?> ResolveLatestVersionAsync(string pluginId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(pluginId))
                return null;

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                string? version = await _client.GetLatestVersionAsync(pluginId, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(version))
                    return version.Trim();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.Debug($"ResolveLatestVersionAsync API failed for {pluginId}: {ex.Message}");
            }

            string sourceUrl = MarketplaceConfig.UpdateSourceUrl;
            if (MarketplaceConfig.IsFolderSource(sourceUrl))
                return null;

            string latestReleaseUrl = MarketplaceConfig.BuildLegacyPluginUrl($"{pluginId}/LATEST_RELEASE", sourceUrl);
            using var request = new HttpRequestMessage(HttpMethod.Get, latestReleaseUrl);
            string? authorization = _ui.Authorization;
            if (!string.IsNullOrWhiteSpace(authorization))
            {
                byte[] authBytes = Encoding.ASCII.GetBytes(authorization);
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
            }

            try
            {
                using HttpResponseMessage response = await LegacyHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                string legacyVersion = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(legacyVersion) ? null : legacyVersion.Trim();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.Debug($"ResolveLatestVersionAsync legacy fallback failed for {pluginId}: {ex.Message}");
                return null;
            }
        }

        public async Task<string?> ResolveExpectedHashAsync(string pluginId, string version, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(version))
                return null;

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                MarketplacePluginDetail? detail = await _client.GetPluginDetailAsync(pluginId, cancellationToken).ConfigureAwait(false);
                return detail?.Versions
                    .Concat(detail.ArchivedVersions)
                    .FirstOrDefault(item => string.Equals(item.Version, version, StringComparison.OrdinalIgnoreCase))
                    ?.FileHash;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.Debug($"ResolveExpectedHashAsync failed for {pluginId} v{version}: {ex.Message}");
                return null;
            }
        }

        public async Task<string?> EnsurePackageAvailableAsync(MarketplacePackageRequest request, bool showFailureDialog = true, CancellationToken cancellationToken = default)
            => (await PrepareSinglePackageAsync(request, showFailureDialog, cancellationToken).ConfigureAwait(false))?.Path;

        private async Task<MarketplacePreparedPackage?> PrepareSinglePackageAsync(MarketplacePackageRequest request,
            bool showFailureDialog, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_ui.DownloadDirectory);

            var (cached, download) = await PreparePackageAsync(request, showFailureDialog, cancellationToken).ConfigureAwait(false);
            if (cached != null) return cached;
            if (download == null) return null;

            cancellationToken.ThrowIfCancellationRequested();
            _ui.ShowDownloadWindow();
            return await StartDownloadAsync(download, showFailureDialog, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<IReadOnlyList<MarketplacePreparedPackage>> PreparePackagesAsync(IEnumerable<MarketplacePackageRequest> requests,
            bool showFailureDialog, bool showDownloadWindow, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<MarketplacePackageRequest> distinctRequests = GetDistinctRequests(requests);

            if (distinctRequests.Count == 0)
                return Array.Empty<MarketplacePreparedPackage>();

            Directory.CreateDirectory(_ui.DownloadDirectory);

            List<MarketplacePreparedPackage> packages = new();
            List<PackageDownload> missingRequests = new();
            foreach (MarketplacePackageRequest request in distinctRequests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (cached, download) = await PreparePackageAsync(request, showFailureDialog, cancellationToken).ConfigureAwait(false);
                if (cached != null) packages.Add(cached);
                if (download != null) missingRequests.Add(download);
            }

            if (missingRequests.Count > 0)
            {
                if (showDownloadWindow)
                    _ui.ShowDownloadWindow();
                Task<MarketplacePreparedPackage?>[] downloadTasks = missingRequests
                    .Select(item => StartDownloadAsync(item, showFailureDialog, cancellationToken))
                    .ToArray();

                MarketplacePreparedPackage?[] downloaded = await Task.WhenAll(downloadTasks).ConfigureAwait(false);
                packages.AddRange(downloaded.OfType<MarketplacePreparedPackage>());
            }

            return packages
                .DistinctBy(package => package.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async Task<(MarketplacePreparedPackage? Cached, PackageDownload? Download)> PreparePackageAsync(MarketplacePackageRequest request,
            bool showFailureDialog, CancellationToken cancellationToken)
        {
            string downloadUrl = request.SourceUrl == null
                ? _client.GetDownloadUrl(request.PluginId, request.Version)
                : MarketplaceClient.BuildDownloadUrl(request.SourceUrl, request.PluginId, request.Version);
            if (MarketplaceConfig.IsFolderSource(downloadUrl))
                return await Task.Run(() => PrepareOfflinePackageAsync(request, downloadUrl, showFailureDialog, cancellationToken), cancellationToken).ConfigureAwait(false);

            var download = new PackageDownload(request, downloadUrl, request.ExpectedHash, IsOffline: false)
            {
                HistoryEndpoint = Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri)
                    ? UpdateHistoryDeviceIdentity.TryGetHistoryEndpointForRequest(uri) : null
            };

            // A shared cache filename does not identify the source. Let the downloader validate against the requested URL.
            if (request.SourceUrl != null && string.IsNullOrWhiteSpace(request.ExpectedHash))
                return (null, download);

            string? existingFile = _client.GetExistingFileIfValid(_ui.DownloadDirectory, request.PluginId, request.Version, request.ExpectedHash);
            if (existingFile != null)
            {
                log.Info($"Marketplace package cache hit: {request.PluginId} v{request.Version} -> {existingFile}");
                return (new MarketplacePreparedPackage(existingFile, request, HistoryEndpoint: download.HistoryEndpoint), null);
            }

            MoveInvalidPreferredPackageToRecovery(request);
            return (null, download);
        }

        private async Task<(MarketplacePreparedPackage? Cached, PackageDownload? Download)> PrepareOfflinePackageAsync(MarketplacePackageRequest request,
            string downloadUrl, bool showFailureDialog, CancellationToken cancellationToken)
        {
            if (!OfflineUpdateFolder.TryResolveDownloadIntegrity(downloadUrl, request.ExpectedHash, out string? sourcePath,
                out string? expectedHash, out string? error) || sourcePath == null || expectedHash == null)
            {
                string message = error ?? Resources.MarketplaceLoadFailed;
                log.Warn($"Unable to prepare offline marketplace package {request.PluginId} v{request.Version}: {message}");
                if (showFailureDialog) _ui.ShowWarning(message, Resources.PluginManagerWindow);
                return (null, null);
            }

            foreach (string path in EnumerateOfflineCacheCandidates(request))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!PluginUpdater.IsPluginPackageFileReady(path)) continue;
                OfflinePackageReceipt? receipt = await OfflineUpdateFolder.VerifyPackageAsync(downloadUrl, path, expectedHash, cancellationToken).ConfigureAwait(false);
                if (receipt != null)
                    return (new MarketplacePreparedPackage(path, request, receipt), null);
            }

            // A ready package with other bytes can belong to another source. Keep it and let the downloader choose a free name.
            return (null, new PackageDownload(request, downloadUrl, expectedHash, IsOffline: true));
        }

        private IEnumerable<string> EnumerateOfflineCacheCandidates(MarketplacePackageRequest request)
        {
            string preferred = GetPackageFileName(request);
            yield return Path.Combine(_ui.DownloadDirectory, preferred);
            foreach (string path in Directory.EnumerateFiles(_ui.DownloadDirectory, "*.cvxp"))
            {
                string name = Path.GetFileName(path);
                if (DownloadPathResolver.IsCollisionVariant(name, preferred))
                    yield return path;
            }
        }

        private void MoveInvalidPreferredPackageToRecovery(MarketplacePackageRequest request)
        {
            string filePath = Path.Combine(_ui.DownloadDirectory, GetPackageFileName(request));
            if (!File.Exists(filePath))
                return;

            bool isValid = false;
            try
            {
                isValid = _client.VerifyFileHash(filePath, request.ExpectedHash);
            }
            catch (Exception ex)
            {
                log.Debug($"Marketplace package cache validation failed for {request.PluginId} v{request.Version}: {ex.Message}");
            }

            if (isValid)
                return;

            string? recoveryPath = TryMovePackageToRecovery(filePath);
            if (recoveryPath == null)
                return;

            TryDeleteFile(filePath + ".aria2");
            log.Warn($"Moved unreadable marketplace package cache to recovery storage: {recoveryPath}");
        }

        private static string? TryMovePackageToRecovery(string filePath)
        {
            try
            {
                string sourcePath = Path.GetFullPath(filePath);
                string recoveryDirectory = Path.Combine(Path.GetDirectoryName(sourcePath)!, "Recovery");
                Directory.CreateDirectory(recoveryDirectory);
                string recoveryFileName = $"{Path.GetFileNameWithoutExtension(sourcePath)}-unreadable-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}{Path.GetExtension(sourcePath)}";
                string recoveryPath = Path.Combine(recoveryDirectory, recoveryFileName);
                File.Move(sourcePath, recoveryPath);
                return recoveryPath;
            }
            catch (Exception ex)
            {
                log.Warn($"Failed to preserve unreadable marketplace package cache '{filePath}': {ex.Message}");
                return null;
            }
        }

        public async Task<bool> OpenDownloadedPackageFolderAsync(MarketplacePackageRequest request, CancellationToken cancellationToken = default)
        {
            string? packagePath = await EnsurePackageAvailableAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(packagePath))
                return false;

            string? folderPath = Path.GetDirectoryName(packagePath);
            _ui.OpenFolder(folderPath);
            return true;
        }

        public async Task<bool> InstallPackageAsync(MarketplacePackageRequest request, string? restartArguments = null, CancellationToken cancellationToken = default)
        {
            MarketplacePreparedPackage? package = await PrepareSinglePackageAsync(request, showFailureDialog: true,
                cancellationToken).ConfigureAwait(false);
            if (package == null || string.IsNullOrWhiteSpace(package.Path))
                return false;
            string packagePath = package.Path;

            cancellationToken.ThrowIfCancellationRequested();
            MarketplacePackagePreflight preflight = MarketplacePackagePreflightReader.Read(packagePath, request);
            if (!preflight.IsValid)
            {
                _ui.ShowError(BuildInvalidPackageMessage(preflight.ErrorMessage), Resources.PluginManagerWindow);
                return false;
            }

            await UpdateDownloadHistory.WaitForPackageDeliveriesAsync([packagePath], cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return _installer.TryInstallFromSource(restartArguments, package.HistoryEndpoint, packagePath);
        }

        public bool TryValidateBatchInstall(IEnumerable<string> packagePaths, IEnumerable<MarketplacePackageRequest>? requests = null)
        {
            MarketplacePackageRequest[] requestSnapshot = requests?.ToArray() ?? Array.Empty<MarketplacePackageRequest>();
            List<MarketplacePackagePreflight> preflights = packagePaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => MarketplacePackagePreflightReader.Read(path, FindRequestForPackagePath(path, requestSnapshot)))
                .ToList();
            return ValidatePreflights(preflights, showError: true);
        }

        internal bool ValidatePreparedPackages(IEnumerable<MarketplacePreparedPackage> packages, bool showError)
            => ValidatePreflights(packages.Select(package => MarketplacePackagePreflightReader.Read(package.Path, package.Request)), showError);

        private bool ValidatePreflights(IEnumerable<MarketplacePackagePreflight> preflights, bool showError)
        {
            MarketplacePackagePreflight? invalid = preflights.FirstOrDefault(item => !item.IsValid);
            if (invalid != null)
            {
                log.Warn($"Rejected marketplace package: {invalid.ErrorMessage}");
                if (showError)
                    _ui.ShowError(BuildInvalidPackageMessage(invalid.ErrorMessage), Resources.PluginManagerWindow);
                return false;
            }

            return true;
        }

        public void StartBackgroundBatchInstall(IEnumerable<MarketplacePackageRequest> requests, string? restartArguments = null, Action? onEmpty = null, CancellationToken cancellationToken = default)
        {
            _ = InstallBatchAsync(requests, restartArguments, onEmpty, cancellationToken);
        }

        internal async Task<bool> InstallBatchAsync(IEnumerable<MarketplacePackageRequest> requests, string? restartArguments, Action? onEmpty, CancellationToken cancellationToken)
        {
            try
            {
                List<MarketplacePackageRequest> distinctRequests = GetDistinctRequests(requests);
                IReadOnlyList<MarketplacePreparedPackage> packages = await PreparePackagesAsync(distinctRequests,
                    showFailureDialog: false, showDownloadWindow: true, cancellationToken).ConfigureAwait(false);
                if (packages.Count == 0)
                {
                    RunOnUIThread(() => onEmpty?.Invoke());
                    return false;
                }

                if (packages.Count != distinctRequests.Count)
                {
                    log.Warn($"Marketplace background batch install aborted: expected {distinctRequests.Count} packages, got {packages.Count}.");
                    RunOnUIThread(() => onEmpty?.Invoke());
                    return false;
                }

                string[] packagePaths = packages.Select(package => package.Path).ToArray();
                cancellationToken.ThrowIfCancellationRequested();
                if (!ValidatePreparedPackages(packages, showError: true))
                {
                    RunOnUIThread(() => onEmpty?.Invoke());
                    return false;
                }

                await UpdateDownloadHistory.WaitForPackageDeliveriesAsync(packagePaths, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Uri? endpoint = packages[0].HistoryEndpoint;
                return _installer.TryInstallFromSource(restartArguments,
                    packages.All(package => Equals(package.HistoryEndpoint, endpoint)) ? endpoint : null, packagePaths);
            }
            catch (OperationCanceledException)
            {
                log.Info("Marketplace background batch install canceled.");
            }
            catch (Exception ex)
            {
                log.Error($"Plugin batch installation failed: {ex.Message}", ex);
                RunOnUIThread(() => onEmpty?.Invoke());
            }
            return false;
        }

        private static List<MarketplacePackageRequest> GetDistinctRequests(IEnumerable<MarketplacePackageRequest> requests)
        {
            return requests
                .Where(item => !string.IsNullOrWhiteSpace(item.PluginId) && !string.IsNullOrWhiteSpace(item.Version))
                .GroupBy(item => $"{item.PluginId}|{item.Version}", StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
        }

        internal static (string Id, string Version)? ReadDownloadIdentity(
            string path, MarketplacePackageRequest request, string? verifiedSha256)
        {
            if (!PluginUpdater.IsPluginPackageFileReady(path))
                return null;

            // History records what arrived, even when a different release must be rejected at install time.
            MarketplacePackagePreflight preflight = MarketplacePackagePreflightReader.Read(path, request, checkVersion: false);
            if (!preflight.IsValid)
                return null;

            string? id = preflight.Manifest?.Id?.Trim();
            string? version = preflight.Manifest?.Version?.Trim();
            // A trusted digest ties a legacy package without complete metadata to the selected release.
            if (verifiedSha256 is { Length: 64 } && verifiedSha256.All(Uri.IsHexDigit))
            {
                if (string.IsNullOrWhiteSpace(id))
                    id = request.PluginId.Trim();
                if (string.IsNullOrWhiteSpace(version))
                    version = request.Version.Trim();
            }

            return id is { Length: > 0 and <= 128 } && !id.Any(char.IsControl)
                && version is { Length: > 0 and <= 128 } && !version.Any(char.IsControl) ? (id, version) : null;
        }

        private static async Task RecordVerifiedPluginDownloadAsync(PackageDownload download, string completedPath)
        {
            if (download.HistoryEndpoint is not { } endpoint)
                return;

            try
            {
                var identity = await Task.Run(() => ReadDownloadIdentity(completedPath, download.Request, download.ExpectedHash))
                    .ConfigureAwait(false);
                if (identity is { } package)
                    await UpdateDownloadHistory.RecordPluginDownloadAsync(endpoint, package.Id,
                        download.Request.InstalledVersion, package.Version, completedPath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.Debug("Unable to record a verified plugin package download.", ex);
            }
        }

        private async Task<MarketplacePreparedPackage?> StartDownloadAsync(PackageDownload download, bool showFailureDialog, CancellationToken cancellationToken)
        {
            MarketplacePackageRequest request = download.Request;
            string fileName = GetPackageFileName(request);
            var completionSource = new TaskCompletionSource<(string? Path, bool NetworkTransfer)>(TaskCreationOptions.RunContinuationsAsynchronously);
            DownloadTask? downloadTask = null;

            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            {
                try
                {
                    if (downloadTask != null)
                    {
                        _downloader.CancelDownload(downloadTask);
                    }
                }
                catch (Exception ex)
                {
                    log.Debug($"Cancel marketplace download failed for {request.PluginId} v{request.Version}: {ex.Message}");
                }

                completionSource.TrySetCanceled(cancellationToken);
            });

            try
            {
                downloadTask = _downloader.AddVerifiedDownload(download.Url, _ui.DownloadDirectory, _ui.Authorization, task =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        completionSource.TrySetCanceled(cancellationToken);
                        return;
                    }

                    if (task.Status == DownloadStatus.Deleted)
                    {
                        log.Info($"Marketplace package download was deleted by the user: {request.PluginId} v{request.Version}.");
                        completionSource.TrySetResult(default);
                        return;
                    }

                    if (task.Status != DownloadStatus.Completed)
                    {
                        log.Error($"Marketplace package download failed for {request.PluginId} v{request.Version}: {task.ErrorMessage}");
                        if (showFailureDialog)
                        {
                            _ui.ShowWarning(task.ErrorMessage ?? Resources.MarketplaceLoadFailed, Resources.PluginManagerWindow);
                        }

                        completionSource.TrySetResult(default);
                        return;
                    }

                    completionSource.TrySetResult((task.SavePath, task.CompletedNetworkTransfer));
                }, fileName, download.ExpectedHash);

                if (cancellationToken.IsCancellationRequested)
                {
                    _downloader.CancelDownload(downloadTask);
                    completionSource.TrySetCanceled(cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                completionSource.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                log.Error($"Failed to start marketplace package download for {request.PluginId} v{request.Version}.", ex);
                if (showFailureDialog)
                {
                    _ui.ShowWarning(ex.Message, Resources.PluginManagerWindow);
                }

                completionSource.TrySetResult(default);
            }

            var (completedPath, networkTransfer) = await completionSource.Task.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(completedPath)) return null;
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (download.IsOffline)
                {
                    OfflinePackageReceipt? receipt = await OfflineUpdateFolder.VerifyPackageAsync(download.Url, completedPath,
                        download.ExpectedHash!, cancellationToken).ConfigureAwait(false);
                    if (receipt != null && PluginUpdater.IsPluginPackageFileReady(completedPath))
                        return new MarketplacePreparedPackage(completedPath, request, receipt);
                }
                else if (_client.VerifyFileHash(completedPath, download.ExpectedHash))
                {
                    if (networkTransfer)
                        await RecordVerifiedPluginDownloadAsync(download, completedPath).ConfigureAwait(false);
                    return new MarketplacePreparedPackage(completedPath, request, HistoryEndpoint: download.HistoryEndpoint);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Debug($"Unable to read marketplace package {request.PluginId} v{request.Version}: {ex.Message}");
            }

            log.Error($"Marketplace package hash verification failed for {request.PluginId} v{request.Version}.");
            if (showFailureDialog)
                _ui.ShowError(string.Format(null, DownloadVerificationFailedFormat, request.PluginId, request.Version), Resources.PluginManagerWindow);
            return null;
        }

        private static void TryDeleteFile(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);
            }
            catch (Exception ex)
            {
                log.Warn($"Failed to delete file: {filePath}", ex);
            }
        }

        private static string BuildInvalidPackageMessage(string error)
        {
            return IsChineseUi()
                ? $"插件包预检失败，未执行安装。\n\n{error}"
                : $"Plugin package preflight failed. The package was not installed.\n\n{error}";
        }

        private static bool IsChineseUi()
        {
            return string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase);
        }

        private static MarketplacePackageRequest? FindRequestForPackagePath(string packagePath, IReadOnlyList<MarketplacePackageRequest> requests)
        {
            string fileName = Path.GetFileName(packagePath);
            return requests.FirstOrDefault(request => string.Equals(fileName, GetPackageFileName(request), StringComparison.OrdinalIgnoreCase))
                ?? requests.FirstOrDefault(request => DownloadPathResolver.IsCollisionVariant(fileName, GetPackageFileName(request)));
        }

        private static string GetPackageFileName(MarketplacePackageRequest request) => $"{request.PluginId}-{request.Version}.cvxp";

        private static void RunOnUIThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                action();
                return;
            }

            if (dispatcher.CheckAccess())
            {
                action();
                return;
            }

            dispatcher.InvokeAsync(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    log.Error("Marketplace UI callback failed.", ex);
                }
            });
        }
    }
}
