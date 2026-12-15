using ColorVision.UI.Desktop.Download;
using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI;
using ColorVision.UI.Marketplace;
using ColorVision.Update;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Resources = ColorVision.Properties.Resources;

namespace ColorVision.UI.Tests
{
    public sealed class AutoUpdatePlanTests
    {
        [Fact]
        public void LegacySkippedVersionConfigIsIgnored()
        {
            AutoUpdateConfig? config = JsonConvert.DeserializeObject<AutoUpdateConfig>("""{"IsAutoUpdate":false,"SkippedVersion":"1.4.10.85"}""");

            Assert.NotNull(config);
            Assert.False(config.IsAutoUpdate);
            Assert.Null(JObject.FromObject(config).GetValue("SkippedVersion", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void LegacyPluginAutoUpdateFlagDoesNotOverrideApplicationOptOut()
        {
            AutoUpdateConfig application = JsonConvert.DeserializeObject<AutoUpdateConfig>("""{"IsAutoUpdate":false}""")!;
            MarketplaceWindowConfig marketplace = JsonConvert.DeserializeObject<MarketplaceWindowConfig>("""{"IsAutoUpdate":true,"Width":850}""")!;

            Assert.False(application.IsAutoUpdate);
            Assert.Equal(850, marketplace.Width);
            Assert.DoesNotContain("IsAutoUpdate", JsonConvert.SerializeObject(marketplace), StringComparison.Ordinal);
        }

        [Fact]
        public async Task StartupAndExitWithAutomaticUpdatesDisabledDoNotConnectToTheConfiguredSource()
        {
            IConfigService previousConfig = ConfigService.Instance;
            IReadOnlyList<string> previousSources = MarketplaceConfig.ServiceBaseUrls;
            string previousActiveSource = MarketplaceConfig.UpdateSourceUrl;
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();

            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                AutoUpdateConfig.Instance.IsAutoUpdate = false;
                MarketplaceConfig.SetServiceBaseUrls([$"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}"]);

                await new AutoUpdateService().Initialize().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(CombinedUpdateCoordinator.TryApplyPrefetchedUpdateOnExit());
                Assert.False(server.Pending());
            }
            finally
            {
                TestEnvironment.SetConfig(previousConfig);
                MarketplaceConfig.SetServiceBaseUrls(previousSources);
                MarketplaceConfig.SetActiveServiceBaseUrl(previousActiveSource);
            }
        }

        [Fact]
        public void UpdateSnapshotOptionDefaultsToDisabled()
        {
            ApplicationSnapshotConfig config = new();

            Assert.False(config.CreateSnapshotBeforeUpdate);
        }

        [Fact]
        public void UpdateNetworkOptionDefaultsToDirectConnection()
        {
            UpdateNetworkConfig config = new();

            Assert.True(config.DisableSystemProxyForUpdates);
        }

        [Theory]
        [InlineData(null, "http://xc213618.ddns.me:9998")]
        [InlineData("  ", "http://xc213618.ddns.me:9998")]
        [InlineData("192.168.1.20:9998", "http://192.168.1.20:9998")]
        [InlineData("http://10.0.0.5:9998/; https://mirror.example.test/ ;http://10.0.0.5:9998", "http://10.0.0.5:9998|https://mirror.example.test")]
        [InlineData("ftp://bad; http://user:pw@host:1; not a url", "http://xc213618.ddns.me:9998")]
        [InlineData(@"D:\CV Updates\; \\server\share\CVUpdates; file:///E:/u", "file:///D:/CV%20Updates|file://server/share/CVUpdates|file:///E:/u")]
        public void UpdateServerAddressesAreNormalizedInOrder(string? input, string expected)
        {
            Assert.Equal(expected.Split('|'), UI.Marketplace.MarketplaceConfig.ParseServiceBaseUrls(input));
        }

        [Theory]
        [InlineData("10.1.2.3", true)]
        [InlineData("172.20.0.1", true)]
        [InlineData("192.168.31.86", true)]
        [InlineData("100.64.0.1", true)]
        [InlineData("fd00::1", true)]
        [InlineData("172.32.0.1", false)]
        [InlineData("8.8.8.8", false)]
        public void InternalAddressesAllowUpdatesWithoutInternet(string address, bool expected)
        {
            Assert.Equal(expected, WindowsNetworkState.IsPrivate(System.Net.IPAddress.Parse(address)));
        }

        [Fact]
        public void LatestVersionChecksReuseOnlyTheSameInFlightRequest()
        {
            LatestVersionCheckRequestCache requests = new();
            TaskCompletionSource<LatestVersionCheckResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            LatestVersionCheckResult result = new(new Version(1, 4, 10, 130), UpdateServerCheckStatus.Success);
            int requestCount = 0;
            Func<Task<LatestVersionCheckResult>> requestFactory = () =>
            {
                requestCount++;
                return requestCount == 1 ? completion.Task : Task.FromResult(result);
            };

            Task<LatestVersionCheckResult> first = requests.GetOrCreate(
                "https://updates.example.test/api/app/latest-version",
                requestFactory,
                out bool firstReused);
            Task<LatestVersionCheckResult> second = requests.GetOrCreate(
                "https://updates.example.test/api/app/latest-version",
                requestFactory,
                out bool secondReused);

            Assert.False(firstReused);
            Assert.True(secondReused);
            Assert.Same(first, second);
            Assert.Equal(1, requestCount);

            completion.SetResult(result);
            Task<LatestVersionCheckResult> third = requests.GetOrCreate(
                "https://updates.example.test/api/app/latest-version",
                requestFactory,
                out bool thirdReused);

            Assert.False(thirdReused);
            Assert.NotSame(first, third);
            Assert.Equal(2, requestCount);
        }

        [Theory]
        [InlineData("1.4.13.29", "1.4.13.29")]
        [InlineData("1.4.13.28", "1.4.13.29")]
        [InlineData("1.3.1.1", "1.4.13.29")]
        public void ReinstallUsesTheLatestFullInstallerEvenWhenAlreadyUpToDate(string current, string latest)
        {
            Version latestVersion = new(latest);
            AutoUpdatePlan? plan = AutoUpdater.BuildReinstallPlan(
                new Version(current), new LatestVersionCheckResult(latestVersion, UpdateServerCheckStatus.Success));

            Assert.NotNull(plan);
            Assert.False(plan.IsIncremental);
            Assert.Equal(latestVersion, plan.TargetVersion);
            Assert.Equal(new[] { latestVersion }, plan.VersionsToApply);
        }

        [Theory]
        [InlineData((int)UpdateServerCheckStatus.NoInternetConnection, "1.4.13.29")]
        [InlineData((int)UpdateServerCheckStatus.ServerUnavailable, "1.4.13.29")]
        [InlineData((int)UpdateServerCheckStatus.Success, "0.0")]
        public void ReinstallDoesNotUseStaleOrMissingVersionMetadata(int status, string latest)
        {
            Assert.Null(AutoUpdater.BuildReinstallPlan(new Version(1, 4, 13, 29),
                new LatestVersionCheckResult(new Version(latest), (UpdateServerCheckStatus)status)));
        }

        [Fact]
        public void ReinstallRemainsAvailableWithoutUpdatesAndDisablesWhileBusy()
        {
            UpdatePreviewDialogContext context = new() { IsChecking = true };
            List<string?> changedProperties = new();
            context.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

            Assert.False(context.CanReinstall);
            context.IsChecking = false;
            Assert.False(context.CanConfirm);
            Assert.True(context.CanReinstall);
            Assert.Contains(nameof(context.CanReinstall), changedProperties);

            changedProperties.Clear();
            context.IsUpdating = true;
            Assert.False(context.CanReinstall);
            Assert.Contains(nameof(context.CanReinstall), changedProperties);
            context.IsUpdating = false;
            Assert.True(context.CanReinstall);
        }

        [Fact]
        public void PreviewStateTransitionPreservesUpdateOptionsMadeWhileChecking()
        {
            UpdatePreviewDialogContext checkingContext = new()
            {
                CreateSnapshotBeforeUpdate = true,
                DisableSystemProxyForUpdates = true,
            };
            UpdatePreviewDialogContext loadedContext = new()
            {
                CreateSnapshotBeforeUpdate = false,
                DisableSystemProxyForUpdates = false,
            };

            checkingContext.CopyFrom(loadedContext);

            Assert.True(checkingContext.CreateSnapshotBeforeUpdate);
            Assert.True(checkingContext.DisableSystemProxyForUpdates);
        }

        [Fact]
        public void SameSeriesBuildJumpUsesOrderedIncrementalPackages()
        {
            AutoUpdatePlan? plan = AutoUpdater.BuildUpdatePlan(new Version(1, 4, 7, 11), new Version(1, 4, 9, 14));

            Assert.NotNull(plan);
            Assert.True(plan.IsIncremental);
            Assert.Equal(
                new[] { new Version(1, 4, 8, 1), new Version(1, 4, 9, 1), new Version(1, 4, 9, 14) },
                plan.VersionsToApply);
        }

        [Fact]
        public void VeryOldSameSeriesVersionUsesEveryRequiredCheckpoint()
        {
            AutoUpdatePlan? plan = AutoUpdater.BuildUpdatePlan(new Version(1, 4, 1, 1), new Version(1, 4, 10, 82));

            Assert.NotNull(plan);
            Assert.True(plan.IsIncremental);
            Assert.Equal(
                new[]
                {
                    new Version(1, 4, 2, 1),
                    new Version(1, 4, 3, 1),
                    new Version(1, 4, 4, 1),
                    new Version(1, 4, 5, 1),
                    new Version(1, 4, 6, 1),
                    new Version(1, 4, 7, 1),
                    new Version(1, 4, 8, 1),
                    new Version(1, 4, 9, 1),
                    new Version(1, 4, 10, 1),
                    new Version(1, 4, 10, 82),
                },
                plan.VersionsToApply);
        }

        [Fact]
        public void DifferentMinorUsesFullPackage()
        {
            AutoUpdatePlan? plan = AutoUpdater.BuildUpdatePlan(new Version(1, 4, 7, 11), new Version(1, 5, 4, 5));

            Assert.NotNull(plan);
            Assert.False(plan.IsIncremental);
            Assert.Equal(new[] { new Version(1, 5, 4, 5) }, plan.VersionsToApply);
        }

        [Fact]
        public void DifferentMajorWithSameMinorUsesFullPackage()
        {
            AutoUpdatePlan? plan = AutoUpdater.BuildUpdatePlan(new Version(1, 4, 7, 11), new Version(2, 4, 1, 1));

            Assert.NotNull(plan);
            Assert.False(plan.IsIncremental);
            Assert.Equal(new[] { new Version(2, 4, 1, 1) }, plan.VersionsToApply);
        }

        [Fact]
        public void RevisionOnlyUpdateUsesTargetIncrementalPackage()
        {
            AutoUpdatePlan? plan = AutoUpdater.BuildUpdatePlan(new Version(1, 4, 9, 1), new Version(1, 4, 9, 14));

            Assert.NotNull(plan);
            Assert.True(plan.IsIncremental);
            Assert.Equal(new[] { new Version(1, 4, 9, 14) }, plan.VersionsToApply);
        }

        [Theory]
        [InlineData("1.4.9.14", "1.4.9.14")]
        [InlineData("1.4.9.14", "1.4.9.13")]
        public void NonNewerVersionHasNoUpdatePlan(string current, string latest)
        {
            Assert.Null(AutoUpdater.BuildUpdatePlan(new Version(current), new Version(latest)));
        }

        [Fact]
        public void ApplicationPackageNamesKeepTheirExecutableAndArchiveExtensions()
        {
            Version version = new(1, 4, 10, 82);

            Assert.Equal("ColorVision-1.4.10.82.exe", AutoUpdater.GetReleasePackageFileName(version));
            Assert.Equal("ColorVision-Update-[1.4.10.82].cvx", AutoUpdater.GetIncrementalPackageFileName(version));
        }

        [Fact]
        public void LegacyZipNamedUpdatePackageIsNotHandledAsApplicationUpdate()
        {
            string tempDirectory = Directory.CreateTempSubdirectory("ColorVisionLegacyUpdatePackageTest-").FullName;
            string packagePath = Path.Combine(tempDirectory, "ColorVision-Update-[1.4.10.82].zip");

            try
            {
                using (ZipArchive archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
                {
                    using Stream stream = archive.CreateEntry("ColorVision.exe").Open();
                    stream.WriteByte(1);
                }

                Assert.False(new ZipPluginPackageFileProcessor().OpenFile(packagePath).Handled);
            }
            finally
            {
                Directory.Delete(tempDirectory, true);
            }
        }

        [Fact]
        public void MissingIncrementalPackageRequiresFullInstallerFallback()
        {
            Assert.True(AutoUpdater.RequiresFullInstallerFallback(expectedPackageCount: 3, availablePackageCount: 2));
            Assert.False(AutoUpdater.RequiresFullInstallerFallback(expectedPackageCount: 3, availablePackageCount: 3));
        }

        [Fact]
        public void IncrementalPackageCacheRequiresACompleteReadableArchive()
        {
            string tempDirectory = Directory.CreateTempSubdirectory("ColorVisionUpdatePackageTest-").FullName;
            string packagePath = Path.Combine(tempDirectory, "ColorVision-Update-[1.4.10.82].cvx");

            try
            {
                File.WriteAllText(packagePath, "not a zip archive");
                Assert.False(AutoUpdater.IsIncrementalPackageFileReady(packagePath));
                string? recoveryPath = AutoUpdater.MoveInvalidApplicationPackageToRecovery(packagePath, isIncremental: true);
                Assert.False(File.Exists(packagePath));
                Assert.NotNull(recoveryPath);
                Assert.True(File.Exists(recoveryPath));
                Assert.Equal("not a zip archive", File.ReadAllText(recoveryPath));

                using (ZipArchive archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
                {
                    using Stream stream = archive.CreateEntry("ColorVision.exe").Open();
                    stream.WriteByte(1);
                }

                Assert.True(AutoUpdater.IsIncrementalPackageFileReady(packagePath));
                Assert.Null(AutoUpdater.MoveInvalidApplicationPackageToRecovery(packagePath, isIncremental: true));

                string legacyZipPath = Path.ChangeExtension(packagePath, ".zip");
                File.Copy(packagePath, legacyZipPath);
                Assert.False(AutoUpdater.IsIncrementalPackageFileReady(legacyZipPath));

                File.WriteAllText(packagePath + ".aria2", string.Empty);
                Assert.False(AutoUpdater.IsIncrementalPackageFileReady(packagePath));
                Assert.Null(AutoUpdater.MoveInvalidApplicationPackageToRecovery(packagePath, isIncremental: true));
                Assert.True(File.Exists(packagePath));
            }
            finally
            {
                Directory.Delete(tempDirectory, true);
            }
        }

        [Fact]
        public void FullInstallerCacheRequiresACompletePortableExecutable()
        {
            string tempDirectory = Directory.CreateTempSubdirectory("ColorVisionFullInstallerTest-").FullName;
            string installerPath = Path.Combine(tempDirectory, "ColorVision-1.4.10.83.exe");

            try
            {
                File.WriteAllText(installerPath, "not an executable");
                Assert.False(AutoUpdater.IsFullInstallerFileReady(installerPath));
                Assert.False(AutoUpdater.IsApplicationPackageFileReady(installerPath, isIncremental: false));
                string? recoveryPath = AutoUpdater.MoveInvalidApplicationPackageToRecovery(installerPath, isIncremental: false);
                Assert.False(File.Exists(installerPath));
                Assert.NotNull(recoveryPath);
                Assert.True(File.Exists(recoveryPath));
                Assert.Equal("not an executable", File.ReadAllText(recoveryPath));

                byte[] portableExecutable = new byte[68];
                portableExecutable[0] = (byte)'M';
                portableExecutable[1] = (byte)'Z';
                BitConverter.GetBytes(64).CopyTo(portableExecutable, 0x3C);
                portableExecutable[64] = (byte)'P';
                portableExecutable[65] = (byte)'E';
                File.WriteAllBytes(installerPath, portableExecutable);

                Assert.True(AutoUpdater.IsFullInstallerFileReady(installerPath));
                Assert.Null(AutoUpdater.MoveInvalidApplicationPackageToRecovery(installerPath, isIncremental: false));

                File.WriteAllText(installerPath + ".aria2", string.Empty);
                Assert.False(AutoUpdater.IsFullInstallerFileReady(installerPath));
                Assert.Null(AutoUpdater.MoveInvalidApplicationPackageToRecovery(installerPath, isIncremental: false));
                Assert.True(File.Exists(installerPath));
            }
            finally
            {
                Directory.Delete(tempDirectory, true);
            }
        }

        [Fact]
        public void ApplicationPackageCacheRejectsAValidPackageWithTheWrongTargetVersion()
        {
            string tempDirectory = Directory.CreateTempSubdirectory("ColorVisionPackageVersionTest-").FullName;
            string sourceExecutable = typeof(AutoUpdater).Assembly.Location;
            string? fileVersion = FileVersionInfo.GetVersionInfo(sourceExecutable).FileVersion;
            Assert.True(Version.TryParse(fileVersion, out Version? expectedVersion));
            Version wrongVersion = new(expectedVersion.Major, expectedVersion.Minor, expectedVersion.Build, expectedVersion.Revision + 1);
            string packagePath = Path.Combine(tempDirectory, $"ColorVision-Update-[{expectedVersion}].cvx");
            string installerPath = Path.Combine(tempDirectory, $"ColorVision-{expectedVersion}.exe");

            try
            {
                using (ZipArchive archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
                {
                    ZipArchiveEntry entry = archive.CreateEntry("ColorVision.exe");
                    using Stream source = File.OpenRead(sourceExecutable);
                    using Stream destination = entry.Open();
                    source.CopyTo(destination);
                }
                File.Copy(sourceExecutable, installerPath);

                Assert.True(AutoUpdater.IsApplicationPackageFileReady(packagePath, isIncremental: true, expectedVersion));
                Assert.False(AutoUpdater.IsApplicationPackageFileReady(packagePath, isIncremental: true, wrongVersion));
                Assert.True(AutoUpdater.IsApplicationPackageFileReady(installerPath, isIncremental: false, expectedVersion));
                Assert.False(AutoUpdater.IsApplicationPackageFileReady(installerPath, isIncremental: false, wrongVersion));
            }
            finally
            {
                Directory.Delete(tempDirectory, true);
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void IncrementalCacheFindsThePackageUnderTheDownloadersReservedName(bool useGuid, bool reserveAgain)
        {
            string tempDirectory = Directory.CreateTempSubdirectory("ColorVisionUniqueIncrementalCacheTest-").FullName;
            string canonicalFileName = "ColorVision-Update-[1.4.10.84].cvx";
            string canonicalPath = Path.Combine(tempDirectory, canonicalFileName);

            try
            {
                File.WriteAllText(canonicalPath, "partial");
                File.WriteAllText(canonicalPath + ".aria2", string.Empty);
                string uniquePath = DownloadPathResolver.GetUniqueFilePath(tempDirectory, canonicalFileName, useGuid ? _ => true : null);
                if (reserveAgain)
                {
                    File.WriteAllText(uniquePath + ".aria2", string.Empty);
                    uniquePath = DownloadPathResolver.GetUniqueFilePath(tempDirectory, Path.GetFileName(uniquePath));
                }
                WriteValidIncrementalPackage(uniquePath);

                Assert.Equal(uniquePath, AutoUpdater.FindReadyApplicationPackagePath(tempDirectory, canonicalFileName, isIncremental: true));
            }
            finally
            {
                Directory.Delete(tempDirectory, true);
            }
        }

        [Theory]
        [InlineData("(2)")]
        [InlineData(" (2)")]
        [InlineData("_20251009080102")]
        public void FullInstallerCacheDoesNotConfuseSimilarVersionWithUniqueName(string suffix)
        {
            string tempDirectory = Directory.CreateTempSubdirectory("ColorVisionUniqueFullCacheTest-").FullName;
            string canonicalFileName = "ColorVision-1.4.1.1.exe";
            string otherVersionPath = Path.Combine(tempDirectory, "ColorVision-1.4.1.10(1).exe");
            string uniquePath = Path.Combine(tempDirectory, $"ColorVision-1.4.1.1{suffix}.exe");

            try
            {
                WriteValidPortableExecutable(otherVersionPath);
                Assert.Null(AutoUpdater.FindReadyApplicationPackagePath(tempDirectory, canonicalFileName, isIncremental: false));

                WriteValidPortableExecutable(uniquePath);
                Assert.Equal(uniquePath, AutoUpdater.FindReadyApplicationPackagePath(tempDirectory, canonicalFileName, isIncremental: false));
            }
            finally
            {
                Directory.Delete(tempDirectory, true);
            }
        }

        [Theory]
        [InlineData(3, 2, 2, 2, (int)CombinedIncrementalCompletionAction.DownloadFullInstaller)]
        [InlineData(3, 3, 2, 1, (int)CombinedIncrementalCompletionAction.ApplyApplicationOnly)]
        [InlineData(3, 3, 2, 2, (int)CombinedIncrementalCompletionAction.ApplyCombinedUpdate)]
        public void CombinedUpdateKeepsApplicationAndPluginFailuresIndependent(
            int expectedApplicationPackages,
            int availableApplicationPackages,
            int expectedPluginPackages,
            int availablePluginPackages,
            int expectedAction)
        {
            Assert.Equal(
                (CombinedIncrementalCompletionAction)expectedAction,
                CombinedUpdateCoordinator.DetermineCombinedIncrementalCompletionAction(
                    expectedApplicationPackages,
                    availableApplicationPackages,
                    expectedPluginPackages,
                    availablePluginPackages));
        }

        [Theory]
        [InlineData(true, false, true, true, true, (int)ExitUpdateContent.Plugins)]
        [InlineData(true, true, false, true, true, (int)ExitUpdateContent.Plugins)]
        [InlineData(true, true, true, true, false, (int)ExitUpdateContent.Application)]
        [InlineData(true, true, true, true, true, (int)(ExitUpdateContent.Application | ExitUpdateContent.Plugins))]
        [InlineData(true, false, true, false, false, (int)ExitUpdateContent.None)]
        public void ExitUpdateKeepsReadyApplicationAndPluginPackagesIndependent(
            bool hasApplicationUpdate,
            bool isIncrementalApplicationUpdate,
            bool applicationPackagesReady,
            bool hasPluginUpdates,
            bool pluginPackagesReady,
            int expectedContent)
        {
            Assert.Equal(
                (ExitUpdateContent)expectedContent,
                CombinedUpdateCoordinator.DetermineExitUpdateContent(
                    hasApplicationUpdate,
                    isIncrementalApplicationUpdate,
                    applicationPackagesReady,
                    hasPluginUpdates,
                    pluginPackagesReady));
        }

        [Fact]
        public void StartupPrefetchUsesCurrentHostForPluginsWhenApplicationRequiresFullInstaller()
        {
            Version currentVersion = new(1, 4, 10, 86);
            AutoUpdatePlan fullApplicationPlan = new()
            {
                CurrentVersion = currentVersion,
                LatestVersion = new Version(1, 5, 1, 1),
                VersionsToApply = [new Version(1, 5, 1, 1)],
                IsIncremental = false,
            };

            Assert.Equal(
                currentVersion,
                CombinedUpdateCoordinator.ResolvePluginPlanHostVersion(
                    fullApplicationPlan,
                    currentVersion,
                    includeCurrentHostPluginUpdatesWhenFullApplicationUpdate: true));
        }

        [Fact]
        public void InteractiveFullInstallerDoesNotOfferAPluginPlanItCannotApplyTogether()
        {
            Version currentVersion = new(1, 4, 10, 86);
            AutoUpdatePlan fullApplicationPlan = new()
            {
                CurrentVersion = currentVersion,
                LatestVersion = new Version(1, 5, 1, 1),
                VersionsToApply = [new Version(1, 5, 1, 1)],
                IsIncremental = false,
            };

            Assert.Null(
                CombinedUpdateCoordinator.ResolvePluginPlanHostVersion(
                    fullApplicationPlan,
                    currentVersion,
                    includeCurrentHostPluginUpdatesWhenFullApplicationUpdate: false));
        }

        [Fact]
        public void IncrementalApplicationPlanChecksPluginsAgainstItsTargetVersion()
        {
            AutoUpdatePlan incrementalApplicationPlan = new()
            {
                CurrentVersion = new Version(1, 4, 10, 85),
                LatestVersion = new Version(1, 4, 10, 86),
                VersionsToApply = [new Version(1, 4, 10, 86)],
                IsIncremental = true,
            };

            Assert.Equal(
                incrementalApplicationPlan.LatestVersion,
                CombinedUpdateCoordinator.ResolvePluginPlanHostVersion(
                    incrementalApplicationPlan,
                    incrementalApplicationPlan.CurrentVersion,
                    includeCurrentHostPluginUpdatesWhenFullApplicationUpdate: false));
        }

        [Theory]
        [InlineData(true, false, true)]
        [InlineData(false, true, false)]
        [InlineData(false, false, true)]
        [InlineData(true, true, true)]
        public void UpdateCheckReuseRequiresCompatiblePluginCoverage(
            bool existingCurrentHostPlugins,
            bool requestedCurrentHostPlugins,
            bool expected)
        {
            Assert.Equal(
                expected,
                CombinedUpdateCoordinator.CanReusePluginCoverage(existingCurrentHostPlugins, requestedCurrentHostPlugins));
        }

        [Fact]
        public void RefreshFailuresUseOfflineOrUnavailableMessageInsteadOfLatestVersion()
        {
            Assert.Null(CombinedUpdateCoordinator.GetRefreshFailureMessage(UpdateServerCheckStatus.Success));
            Assert.Equal(Resources.UpdatePreviewNoInternetConnectionMessage,
                CombinedUpdateCoordinator.GetRefreshFailureMessage(UpdateServerCheckStatus.NoInternetConnection));
            Assert.Equal(Resources.UpdatePreviewServerUnavailableMessage,
                CombinedUpdateCoordinator.GetRefreshFailureMessage(UpdateServerCheckStatus.ServerUnavailable));
        }

        [Fact]
        public void InteractiveUpdateCheckRetriesOnlyTransientServerFailures()
        {
            Assert.False(CombinedUpdateCoordinator.ShouldRetryInteractiveCheck(UpdateServerCheckStatus.Success));
            Assert.False(CombinedUpdateCoordinator.ShouldRetryInteractiveCheck(UpdateServerCheckStatus.NoInternetConnection));
            Assert.True(CombinedUpdateCoordinator.ShouldRetryInteractiveCheck(UpdateServerCheckStatus.ServerUnavailable));
        }

        [Fact]
        public void PluginOnlySelectionDescribesRestartWithoutBackup()
        {
            UpdatePreviewDialogContext context = new() { IsChecking = false };
            context.Items.Add(new UpdatePreviewItem
            {
                Kind = UpdatePreviewItemKind.Plugin,
                IsSelectable = true,
                IsSelected = true,
            });

            string[] segments = context.SelectionSummary.Split(" · ", StringSplitOptions.None);

            Assert.Equal(2, segments.Length);
            Assert.Equal(Resources.UpdatePreviewSelectionRestartRequired, segments[1]);
        }

        [Fact]
        public void PluginOnlySelectionDescribesOptionalUpdateSnapshot()
        {
            UpdatePreviewDialogContext context = new()
            {
                IsChecking = false,
                CreateSnapshotBeforeUpdate = true,
            };
            context.Items.Add(new UpdatePreviewItem
            {
                Kind = UpdatePreviewItemKind.Plugin,
                IsSelectable = true,
                IsSelected = true,
            });

            string[] segments = context.SelectionSummary.Split(" · ", StringSplitOptions.None);

            Assert.Equal(3, segments.Length);
            Assert.Equal(Resources.UpdatePreviewSelectionCreatesSnapshot, segments[1]);
            Assert.Equal(Resources.UpdatePreviewSelectionRestartRequired, segments[2]);
        }

        private static void WriteValidIncrementalPackage(string packagePath)
        {
            using ZipArchive archive = ZipFile.Open(packagePath, ZipArchiveMode.Create);
            using Stream stream = archive.CreateEntry("ColorVision.exe").Open();
            stream.WriteByte(1);
        }

        private static void WriteValidPortableExecutable(string filePath)
        {
            byte[] portableExecutable = new byte[68];
            portableExecutable[0] = (byte)'M';
            portableExecutable[1] = (byte)'Z';
            BitConverter.GetBytes(64).CopyTo(portableExecutable, 0x3C);
            portableExecutable[64] = (byte)'P';
            portableExecutable[65] = (byte)'E';
            File.WriteAllBytes(filePath, portableExecutable);
        }
    }
}
