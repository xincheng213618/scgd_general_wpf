#pragma warning disable CA1707
using ColorVision.UI.Desktop.Download;
using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;
using ColorVision.Update;
using Newtonsoft.Json;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ColorVision.UI.Tests
{
    [Collection(nameof(MarketplaceConfig))]
    public sealed class MarketplacePackageDownloadServiceTests : IDisposable
    {
        private readonly string _downloadDirectory = Path.Combine(Path.GetTempPath(), nameof(MarketplacePackageDownloadServiceTests), Guid.NewGuid().ToString("N"));
        private string[]? _originalSources;
        private string? _originalActiveSource;

        [Fact]
        public async Task EnsurePackageAvailableAsync_UsesCachedPackageBeforeStartingDownload()
        {
            string cachedPath = Path.Combine(_downloadDirectory, "PluginA-1.0.0.cvxp");
            Directory.CreateDirectory(_downloadDirectory);
            File.WriteAllBytes(cachedPath, new byte[] { 1, 2, 3 });

            var client = new FakeMarketplacePackageClient
            {
                ExistingFileResolver = (_, _, _, _) => cachedPath,
            };
            var downloader = new FakeMarketplacePackageDownloader();
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);

            string? result = await service.EnsurePackageAvailableAsync(CreateRequest("PluginA", "1.0.0"), showFailureDialog: false);

            Assert.Equal(cachedPath, result);
            Assert.Empty(downloader.Invocations);
            Assert.Equal(0, ui.ShowDownloadWindowCalls);
            Assert.Empty(installer.InstallCalls);
        }

        [Fact]
        public async Task EnsurePackageAvailableAsync_DownloadsFromTheSourceCapturedByThePlan()
        {
            string cachedPath = CreatePackage("PluginA", "1.0.0", """{"id":"PluginA","name":"Package from another source"}""");
            var downloader = new FakeMarketplacePackageDownloader();
            var installer = new FakeMarketplacePackageInstaller();
            var client = new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => cachedPath };
            var service = CreateService(client, downloader, installer, new FakeMarketplacePackageUi(_downloadDirectory));
            var request = new MarketplacePackageRequest
            {
                PluginId = "PluginA",
                Version = "1.0.0",
                SourceUrl = "http://relay.test:9998",
            };

            await service.EnsurePackageAvailableAsync(request, showFailureDialog: false);

            Assert.Equal("http://relay.test:9998/api/packages/PluginA/1.0.0", Assert.Single(downloader.Invocations).Url);
            Assert.True(File.Exists(cachedPath));
            Assert.Empty(installer.InstallCalls);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("(2)")]
        [InlineData("_0123456789abcdef0123456789abcdef(1)")]
        public async Task OfflinePreparationReusesOnlyBytesMatchingTheSelectedIndex(string? alternateSuffix)
        {
            var (request, sourcePath, sha256) = CreateOfflinePackage(useMatchingMetadata: alternateSuffix != null);
            string canonicalPath = Path.Combine(_downloadDirectory, "PluginA-1.0.0.cvxp");
            string cachePath = canonicalPath;
            if (alternateSuffix != null)
            {
                canonicalPath = CreatePackage("PluginA", "1.0.0", """{"id":"PluginA","name":"Package from another source"}""");
                cachePath = Path.Combine(_downloadDirectory, $"PluginA-1.0.0{alternateSuffix}.cvxp");
            }
            File.Copy(sourcePath, cachePath);

            var downloader = new FakeMarketplacePackageDownloader();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => canonicalPath },
                downloader, new FakeMarketplacePackageInstaller(), ui);

            MarketplacePreparedPackage package = Assert.Single(await service.PreparePackagesAsync([request], false, false, default));

            Assert.Equal(cachePath, package.Path);
            var receipt = Assert.IsType<OfflinePackageReceipt>(package.OfflineReceipt);
            Assert.Equal(cachePath, receipt.Path);
            Assert.Equal(sha256, receipt.Sha256, ignoreCase: true);
            Assert.Equal(MarketplaceClient.BuildDownloadUrl(request.SourceUrl!, request.PluginId, request.Version), receipt.PackageUrl);
            Assert.True(receipt.IsCurrent());
            Assert.Empty(downloader.Invocations);
            Assert.False(Directory.Exists(Path.Combine(_downloadDirectory, "Recovery")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OfflinePreparationDoesNotUseOrMoveCacheWithMissingOrConflictingIndexHash(bool listed)
        {
            var (request, sourcePath, _) = CreateOfflinePackage(listed, metadataHash: new string('0', 64));
            string cachePath = Path.Combine(_downloadDirectory, "PluginA-1.0.0.cvxp");
            File.Copy(sourcePath, cachePath);
            var downloader = new FakeMarketplacePackageDownloader();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => cachePath },
                downloader, new FakeMarketplacePackageInstaller(), ui);

            Assert.Null(await service.EnsurePackageAvailableAsync(request));

            Assert.True(File.Exists(cachePath));
            Assert.False(Directory.Exists(Path.Combine(_downloadDirectory, "Recovery")));
            Assert.Empty(downloader.Invocations);
            Assert.Single(ui.Warnings);
        }

        [Fact]
        public async Task OfflinePreparationVerifiesTheDownloadedAlternateBeforeReturningIt()
        {
            var (request, sourcePath, sha256) = CreateOfflinePackage();
            string canonicalPath = CreatePackage("PluginA", "1.0.0", """{"id":"PluginA","name":"Other source"}""");
            string alternatePath = Path.Combine(_downloadDirectory, "PluginA-1.0.0(1).cvxp");
            var downloader = new FakeMarketplacePackageDownloader
            {
                DownloadFactory = _ =>
                {
                    File.Copy(sourcePath, alternatePath);
                    return new DownloadTask { Status = DownloadStatus.Completed, SavePath = alternatePath };
                },
            };
            var service = CreateService(new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => canonicalPath },
                downloader, new FakeMarketplacePackageInstaller(), new FakeMarketplacePackageUi(_downloadDirectory));

            MarketplacePreparedPackage package = Assert.Single(await service.PreparePackagesAsync([request], false, false, default));

            Assert.Equal(alternatePath, package.Path);
            Assert.Equal(alternatePath, Assert.IsType<OfflinePackageReceipt>(package.OfflineReceipt).Path);
            Assert.Equal(sha256, downloader.ExpectedSha256, ignoreCase: true);
            Assert.True(File.Exists(canonicalPath));
            Assert.Single(downloader.Invocations);
        }

        [Fact]
        public async Task EnsurePackageAvailableAsync_PreservesInvalidPreferredPackageBeforeDownloading()
        {
            string stalePath = Path.Combine(_downloadDirectory, "PluginA-1.0.0.cvxp");
            Directory.CreateDirectory(_downloadDirectory);
            File.WriteAllBytes(stalePath, new byte[] { 1, 2, 3 });

            int verifyCalls = 0;
            var client = new FakeMarketplacePackageClient
            {
                VerifyFileHashResolver = (_, _) => ++verifyCalls > 1,
            };
            var downloader = new FakeMarketplacePackageDownloader
            {
                DownloadFactory = invocation =>
                {
                    Assert.False(File.Exists(stalePath));
                    string recoveryDirectory = Path.Combine(_downloadDirectory, "Recovery");
                    string recoveryPath = Assert.Single(Directory.EnumerateFiles(recoveryDirectory, "*.cvxp"));
                    Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(recoveryPath));
                    return new DownloadTask
                    {
                        Status = DownloadStatus.Completed,
                        SavePath = Path.Combine(invocation.DownloadDirectory, invocation.FileName),
                    };
                },
            };
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);

            string? result = await service.EnsurePackageAvailableAsync(CreateRequest("PluginA", "1.0.0", "expected-hash"), showFailureDialog: false);

            Assert.Equal(stalePath, result);
            Assert.Single(downloader.Invocations);
            Assert.Equal(2, client.VerifyFileHashCalls);
            Assert.Equal("expected-hash", downloader.ExpectedSha256);
        }

        [Fact]
        public async Task InstallPackageAsync_DoesNotInstallWhenHashVerificationFails()
        {
            var client = new FakeMarketplacePackageClient
            {
                VerifyFileHashResult = false,
            };
            var downloader = new FakeMarketplacePackageDownloader
            {
                DownloadFactory = invocation => new DownloadTask
                {
                    Status = DownloadStatus.Completed,
                    SavePath = Path.Combine(invocation.DownloadDirectory, invocation.FileName),
                },
            };
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);

            bool installed = await service.InstallPackageAsync(CreateRequest("PluginA", "1.0.0", "expected-hash"));

            Assert.False(installed);
            Assert.Single(downloader.Invocations);
            Assert.Empty(installer.InstallCalls);
            Assert.Single(ui.Errors);
            Assert.Equal(1, client.VerifyFileHashCalls);
        }

        [Fact]
        public async Task InstallPackageAsync_ReturnsFalseWhenDownloadFails()
        {
            var client = new FakeMarketplacePackageClient();
            var downloader = new FakeMarketplacePackageDownloader
            {
                DownloadFactory = invocation => new DownloadTask
                {
                    Status = DownloadStatus.Failed,
                    ErrorMessage = "network down",
                    SavePath = Path.Combine(invocation.DownloadDirectory, invocation.FileName),
                },
            };
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);

            bool installed = await service.InstallPackageAsync(CreateRequest("PluginA", "1.0.0"));

            Assert.False(installed);
            Assert.Single(downloader.Invocations);
            Assert.Empty(installer.InstallCalls);
            Assert.Single(ui.Warnings);
            Assert.Equal("network down", ui.Warnings[0]);
            Assert.Equal(0, client.VerifyFileHashCalls);
        }

        [Theory]
        [InlineData("PluginA/bin/entry.dll", "ok", true)]
        [InlineData("plugina/BIN/ENTRY.DLL", "ok", true)]
        [InlineData("PluginA/bin/entry.dll", "", false)]
        [InlineData("Other/bin/entry.dll", "ok", false)]
        [InlineData("PluginA/entry.dll", "ok", false)]
        public void PreflightChecksTheDeclaredEntryInTheManifestDirectory(string entry, string payload, bool accepted)
        {
            string path = CreatePackage("PluginA", "1.0.0", """{"Id":"PluginA","dllpath":"bin\\entry.dll"}""");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
            using (var output = archive.CreateEntry(entry).Open())
                output.Write(Encoding.UTF8.GetBytes(payload));

            Assert.Equal(accepted, MarketplacePackagePreflightReader.Read(path).IsValid);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("""{"id":".."}""")]
        [InlineData("""{"id":"PluginA","dllpath":"../other.dll"}""")]
        public void PreflightRejectsInvalidIdOrEntry(string json)
        {
            string path = CreatePackage("PluginA", "1.0.0", json);
            Assert.False(MarketplacePackagePreflightReader.Read(path).IsValid);
        }

        [Fact]
        public async Task InstallPackageAsync_InstallsPackageThatPassesManifestPreflight()
        {
            string packagePath = CreatePackage("PluginA", "1.0.0", """
                {
                  "id": "PluginA",
                  "name": "Plugin A",
                  "version": "1.0.0"
                }
                """);
            var client = new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => packagePath };
            var downloader = new FakeMarketplacePackageDownloader();
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);

            bool installed = await service.InstallPackageAsync(CreateRequest("PluginA", "1.0.0"));

            Assert.True(installed);
            Assert.Single(installer.InstallCalls);
            Assert.Empty(ui.Errors);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BatchReportsTheHandoffResultAfterAllPackagesAreChecked(bool accepted)
        {
            string path = CreatePackage("PluginA", "1.0.0", """{"id":"PluginA","version":"1.0.0"}""");
            var client = new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => path };
            var installer = new FakeMarketplacePackageInstaller { Accept = accepted };
            var service = CreateService(client, new FakeMarketplacePackageDownloader(), installer, new FakeMarketplacePackageUi(_downloadDirectory));
            bool downloadError = false;
            bool started = await service.InstallBatchAsync([CreateRequest("PluginA", "1.0.0")], null,
                () => downloadError = true, CancellationToken.None);
            Assert.Equal(accepted, started);
            Assert.False(downloadError);
            Assert.Single(installer.InstallCalls);
        }

        [Fact]
        public async Task ValidPackageIsNotReportedAsInstalledWhenHandoffIsDeclined()
        {
            string path = CreatePackage("PluginA", "1.0.0", """{"id":"PluginA","version":"1.0.0"}""");
            var client = new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => path };
            var installer = new FakeMarketplacePackageInstaller { Accept = false };
            var service = CreateService(client, new FakeMarketplacePackageDownloader(), installer, new FakeMarketplacePackageUi(_downloadDirectory));

            Assert.False(await service.InstallPackageAsync(CreateRequest("PluginA", "1.0.0")));
            Assert.Single(installer.InstallCalls);
        }

        [Theory]
        [InlineData("1.0.4.0", "1.0")]
        [InlineData("0.3.0.0", "0.1.0")]
        [InlineData("1.0.0", "1.0.0-preview")]
        public async Task StaleManifestVersionDoesNotBlockSingleOrBatchInstallation(string release, string declared)
        {
            string path = CreatePackage("PluginA", release, $$"""{"id":"PluginA","version":"{{declared}}","dllpath":"PluginA.dll"}""");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
            using (var output = archive.CreateEntry("PluginA/PluginA.dll").Open())
                output.WriteByte(1);
            var client = new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => path };
            var installer = new FakeMarketplacePackageInstaller();
            var service = CreateService(client, new FakeMarketplacePackageDownloader(), installer, new FakeMarketplacePackageUi(_downloadDirectory));
            var request = CreateRequest("PluginA", release);

            Assert.True(await service.InstallPackageAsync(request));
            Assert.Single(installer.InstallCalls);
            Assert.True(service.TryValidateBatchInstall([path], [request]));
            Assert.True(service.ValidatePreparedPackages([new MarketplacePreparedPackage(path, request)], showError: false));
        }

        [Fact]
        public void UnattendedOnlineInstallRequiresMatchingHashAndPluginIdEvenWithStaleVersion()
        {
            string path = CreatePackage("PluginA", "1.0.0", """{"id":"PluginA","version":"0.9"}""");
            string? Find(string? hash) => MarketplaceClient.GetVerifiedExitPackage(_downloadDirectory, "PluginA", "1.0.0", hash);

            Assert.Null(Find(null));
            Assert.Null(Find(new string('0', 64)));
            Assert.Equal(path, Find(MarketplaceClient.ComputeFileHash(path)));
            string wrong = CreatePackage("PluginA", "2.0.0", """{"id":"PluginB","version":"2.0.0"}""");
            Assert.Null(MarketplaceClient.GetVerifiedExitPackage(_downloadDirectory, "PluginA", "2.0.0", MarketplaceClient.ComputeFileHash(wrong)));
        }

        [Fact]
        public async Task InstallPackageAsync_BlocksManifestWhoseIdentityDoesNotMatchRequest()
        {
            string packagePath = CreatePackage("PluginA", "1.0.0", """
                {
                  "id": "DifferentPlugin",
                  "name": "Different Plugin",
                  "version": "1.0.0"
                }
                """);
            var client = new FakeMarketplacePackageClient { ExistingFileResolver = (_, _, _, _) => packagePath };
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, new FakeMarketplacePackageDownloader(), installer, ui);

            bool installed = await service.InstallPackageAsync(CreateRequest("PluginA", "1.0.0"));

            Assert.False(installed);
            Assert.Empty(installer.InstallCalls);
            Assert.Contains("DifferentPlugin", Assert.Single(ui.Errors), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("")]
        [InlineData("(1)(2)")]
        [InlineData("_0123456789abcdef0123456789abcdef")]
        [InlineData("(1)_0123456789abcdef0123456789abcdef(2)")]
        public void TryValidateBatchInstall_BlocksManifestWhoseIdentityDoesNotMatchRequest(string fileSuffix)
        {
            string packagePath = CreatePackage("PluginA", "1.0.0" + fileSuffix, """{"id":"DifferentPlugin","version":"1.0.0"}""");
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(new FakeMarketplacePackageClient(), new FakeMarketplacePackageDownloader(), new FakeMarketplacePackageInstaller(), ui);

            bool valid = service.TryValidateBatchInstall([packagePath], [CreateRequest("PluginA", "1.0.0")]);

            Assert.False(valid);
            Assert.Contains("DifferentPlugin", Assert.Single(ui.Errors), StringComparison.Ordinal);
        }

        [Fact]
        public async Task PreparePackagesAsync_DeduplicatesDuplicateRequests()
        {
            var client = new FakeMarketplacePackageClient
            {
                VerifyFileHashResult = true,
            };
            var downloader = new FakeMarketplacePackageDownloader
            {
                DownloadFactory = invocation => new DownloadTask
                {
                    Status = DownloadStatus.Completed,
                    SavePath = Path.Combine(invocation.DownloadDirectory, invocation.FileName),
                },
            };
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);

            IReadOnlyList<MarketplacePreparedPackage> packages = await service.PreparePackagesAsync(
                new[]
                {
                    CreateRequest("PluginA", "1.0.0", "hash-a"),
                    CreateRequest("PluginA", "1.0.0", "hash-a"),
                    CreateRequest("PluginB", "2.0.0", "hash-b"),
                },
                showFailureDialog: false, showDownloadWindow: true, cancellationToken: default);

            Assert.Equal(2, downloader.Invocations.Count);
            Assert.Equal(2, packages.Count);
            Assert.Contains(packages, package => package.Path == Path.Combine(_downloadDirectory, "PluginA-1.0.0.cvxp"));
            Assert.Contains(packages, package => package.Path == Path.Combine(_downloadDirectory, "PluginB-2.0.0.cvxp"));
        }

        [Fact]
        public async Task PreparePackagesAsync_CanPrefetchWithoutShowingDownloadWindow()
        {
            var client = new FakeMarketplacePackageClient();
            var downloader = new FakeMarketplacePackageDownloader();
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);

            IReadOnlyList<MarketplacePreparedPackage> packages = await service.PreparePackagesAsync(
                new[] { CreateRequest("PluginA", "1.0.0") },
                showFailureDialog: false,
                showDownloadWindow: false, cancellationToken: default);

            Assert.Single(packages);
            Assert.Single(downloader.Invocations);
            Assert.Equal(0, ui.ShowDownloadWindowCalls);
        }

        [Fact]
        public async Task EnsurePackageAvailableAsync_CancelsPendingDownload()
        {
            var client = new FakeMarketplacePackageClient();
            var downloader = new FakeMarketplacePackageDownloader
            {
                CompleteImmediately = false,
            };
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);
            using var cancellationTokenSource = new CancellationTokenSource();

            Task<string?> packageTask = service.EnsurePackageAvailableAsync(
                CreateRequest("PluginA", "1.0.0"),
                showFailureDialog: false,
                cancellationToken: cancellationTokenSource.Token);

            Assert.Single(downloader.Invocations);

            cancellationTokenSource.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => packageTask);
            Assert.Single(downloader.CancelledTasks);
            Assert.Empty(installer.InstallCalls);
            Assert.Empty(ui.Warnings);
            Assert.Empty(ui.Errors);
        }

        [Fact]
        public async Task PreparePackagesAsync_CancelledBatchCancelsStartedDownloads()
        {
            var client = new FakeMarketplacePackageClient();
            var downloader = new FakeMarketplacePackageDownloader
            {
                CompleteImmediately = false,
            };
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);
            using var cancellationTokenSource = new CancellationTokenSource();

            Task<IReadOnlyList<MarketplacePreparedPackage>> packagesTask = service.PreparePackagesAsync(
                new[]
                {
                    CreateRequest("PluginA", "1.0.0"),
                    CreateRequest("PluginB", "2.0.0"),
                },
                showFailureDialog: false, showDownloadWindow: true,
                cancellationToken: cancellationTokenSource.Token);

            Assert.Equal(2, downloader.Invocations.Count);

            cancellationTokenSource.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => packagesTask);
            Assert.Equal(2, downloader.CancelledTasks.Count);
            Assert.Empty(installer.InstallCalls);
        }

        [Fact]
        public async Task PreparePackagesAsync_ReturnsSuccessfulPackagesWhenOneDownloadFails()
        {
            var client = new FakeMarketplacePackageClient();
            var downloader = new FakeMarketplacePackageDownloader
            {
                DownloadFactory = invocation => new DownloadTask
                {
                    Status = invocation.FileName.StartsWith("PluginA", StringComparison.OrdinalIgnoreCase)
                        ? DownloadStatus.Completed
                        : DownloadStatus.Failed,
                    ErrorMessage = "network down",
                    SavePath = Path.Combine(invocation.DownloadDirectory, invocation.FileName),
                },
            };
            var installer = new FakeMarketplacePackageInstaller();
            var ui = new FakeMarketplacePackageUi(_downloadDirectory);
            var service = CreateService(client, downloader, installer, ui);

            IReadOnlyList<MarketplacePreparedPackage> packages = await service.PreparePackagesAsync(
                new[]
                {
                    CreateRequest("PluginA", "1.0.0"),
                    CreateRequest("PluginB", "2.0.0"),
                },
                showFailureDialog: false, showDownloadWindow: true, cancellationToken: default);

            Assert.Equal(Path.Combine(_downloadDirectory, "PluginA-1.0.0.cvxp"), Assert.Single(packages).Path);
            Assert.Equal(2, downloader.Invocations.Count);
            Assert.Empty(ui.Warnings);
            Assert.Empty(installer.InstallCalls);
        }

        public void Dispose()
        {
            if (_originalSources != null)
            {
                MarketplaceConfig.SetServiceBaseUrls(_originalSources);
                if (_originalActiveSource != null) MarketplaceConfig.SetActiveServiceBaseUrl(_originalActiveSource);
            }
            if (Directory.Exists(_downloadDirectory))
            {
                Directory.Delete(_downloadDirectory, recursive: true);
            }
        }

        private static MarketplacePackageDownloadService CreateService(
            FakeMarketplacePackageClient client,
            FakeMarketplacePackageDownloader downloader,
            FakeMarketplacePackageInstaller installer,
            FakeMarketplacePackageUi ui)
        {
            return new MarketplacePackageDownloadService(client, downloader, installer, ui);
        }

        private static MarketplacePackageRequest CreateRequest(string pluginId, string version, string? expectedHash = null)
        {
            return new MarketplacePackageRequest
            {
                PluginId = pluginId,
                Version = version,
                ExpectedHash = expectedHash,
            };
        }

        private string CreatePackage(string pluginId, string version, string manifestJson)
        {
            string packagePath = Path.Combine(_downloadDirectory, $"{pluginId}-{version}.cvxp");
            WritePackage(packagePath, pluginId, manifestJson);
            return packagePath;
        }

        private (MarketplacePackageRequest Request, string SourcePath, string Sha256) CreateOfflinePackage(bool listed = true,
            string? metadataHash = null, bool useMatchingMetadata = false)
        {
            const string relativePath = "plugins/PluginA/PluginA-1.0.0.cvxp";
            string root = Path.Combine(_downloadDirectory, "Offline Source");
            string path = Path.Combine(root, "plugins", "PluginA", "PluginA-1.0.0.cvxp");
            WritePackage(path, "PluginA", """{"id":"PluginA","version":"1.0.0"}""");
            string sha256 = MarketplaceClient.ComputeFileHash(path);
            var files = new Dictionary<string, string>();
            if (listed) files[relativePath] = sha256;
            File.WriteAllText(Path.Combine(root, OfflineUpdateFolder.IndexFileName), JsonConvert.SerializeObject(new { format = 1, files }));

            _originalSources = MarketplaceConfig.ServiceBaseUrls.ToArray();
            _originalActiveSource = MarketplaceConfig.UpdateSourceUrl;
            MarketplaceConfig.ConfigureUpdateSources(root);
            return (new MarketplacePackageRequest
            {
                PluginId = "PluginA",
                Version = "1.0.0",
                SourceUrl = Assert.Single(MarketplaceConfig.ServiceBaseUrls),
                ExpectedHash = useMatchingMetadata ? sha256.ToUpperInvariant() : metadataHash,
            }, path, sha256);
        }

        private static void WritePackage(string packagePath, string pluginId, string manifestJson)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
            using ZipArchive archive = ZipFile.Open(packagePath, ZipArchiveMode.Create);
            ZipArchiveEntry entry = archive.CreateEntry($"{pluginId}/manifest.json");
            using Stream stream = entry.Open();
            using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(manifestJson);
        }

        private sealed class FakeMarketplacePackageClient : IMarketplacePackageClient
        {
            public Func<string, string, string, string?, string?>? ExistingFileResolver { get; set; }
            public Func<string, string?, bool>? VerifyFileHashResolver { get; set; }
            public bool VerifyFileHashResult { get; set; } = true;
            public int VerifyFileHashCalls { get; private set; }

            public Task<string?> GetLatestVersionAsync(string pluginId, CancellationToken cancellationToken = default)
            {
                return Task.FromResult<string?>(null);
            }

            public Task<MarketplacePluginDetail?> GetPluginDetailAsync(string pluginId, CancellationToken cancellationToken = default)
            {
                return Task.FromResult<MarketplacePluginDetail?>(null);
            }

            public string GetDownloadUrl(string pluginId, string version)
            {
                return $"https://example.test/{pluginId}/{version}";
            }

            public bool VerifyFileHash(string filePath, string? expectedHash)
            {
                VerifyFileHashCalls++;
                if (VerifyFileHashResolver != null)
                    return VerifyFileHashResolver(filePath, expectedHash);

                return VerifyFileHashResult;
            }

            public string? GetExistingFileIfValid(string downloadDirectory, string pluginId, string version, string? expectedHash)
            {
                return ExistingFileResolver?.Invoke(downloadDirectory, pluginId, version, expectedHash);
            }
        }

        private sealed class FakeMarketplacePackageDownloader : IMarketplacePackageDownloader
        {
            public List<DownloadInvocation> Invocations { get; } = new();
            public List<DownloadTask> CancelledTasks { get; } = new();
            public Func<DownloadInvocation, DownloadTask>? DownloadFactory { get; set; }
            public bool CompleteImmediately { get; set; } = true;
            public string? ExpectedSha256 { get; private set; }

            public DownloadTask AddVerifiedDownload(string url, string downloadDirectory, string? authorization, Action<DownloadTask> onCompleted, string fileName, string? expectedSha256)
            {
                ExpectedSha256 = expectedSha256;
                return AddDownload(url, downloadDirectory, authorization, onCompleted, fileName);
            }

            public DownloadTask AddDownload(string url, string downloadDirectory, string? authorization, Action<DownloadTask> onCompleted, string fileName)
            {
                var invocation = new DownloadInvocation(url, downloadDirectory, authorization, fileName);
                Invocations.Add(invocation);

                DownloadTask task = DownloadFactory?.Invoke(invocation) ?? new DownloadTask
                {
                    Status = DownloadStatus.Completed,
                    SavePath = Path.Combine(downloadDirectory, fileName),
                };

                if (CompleteImmediately)
                {
                    onCompleted(task);
                }

                return task;
            }

            public void CancelDownload(DownloadTask task)
            {
                CancelledTasks.Add(task);
            }
        }

        private sealed class FakeMarketplacePackageInstaller : IMarketplacePackageInstaller
        {
            public List<InstallInvocation> InstallCalls { get; } = new();
            public bool Accept { get; init; } = true;

            public bool TryInstallFromSource(string? restartArguments, Uri? historyEndpoint, params string[] packagePaths)
            {
                Install(restartArguments, packagePaths);
                return Accept;
            }

            public void Install(string? restartArguments, params string[] packagePaths)
            {
                InstallCalls.Add(new InstallInvocation(restartArguments, packagePaths));
            }
        }

        private sealed class FakeMarketplacePackageUi : IMarketplacePackageUi
        {
            public FakeMarketplacePackageUi(string downloadDirectory)
            {
                DownloadDirectory = downloadDirectory;
            }

            public string DownloadDirectory { get; }
            public string? Authorization { get; set; } = "user:password";
            public int ShowDownloadWindowCalls { get; private set; }
            public List<string> Warnings { get; } = new();
            public List<string> Errors { get; } = new();
            public List<string?> OpenedFolders { get; } = new();

            public void ShowDownloadWindow()
            {
                ShowDownloadWindowCalls++;
            }

            public void ShowWarning(string message, string title)
            {
                Warnings.Add(message);
            }

            public void ShowError(string message, string title)
            {
                Errors.Add(message);
            }

            public void OpenFolder(string? folderPath)
            {
                OpenedFolders.Add(folderPath);
            }
        }

        private sealed record DownloadInvocation(string Url, string DownloadDirectory, string? Authorization, string FileName);
        private sealed record InstallInvocation(string? RestartArguments, IReadOnlyList<string> PackagePaths);
    }
}
