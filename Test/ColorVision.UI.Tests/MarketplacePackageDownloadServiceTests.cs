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

        [Theory]
        [InlineData(null)]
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
