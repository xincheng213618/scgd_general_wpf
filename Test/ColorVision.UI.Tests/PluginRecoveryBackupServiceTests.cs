using ColorVision.Update;
using ColorVision.UI.Plugins;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ColorVision.UI.Tests
{
    public sealed class PluginRecoveryBackupServiceTests : IDisposable
    {
        private readonly string _tempDirectory = Path.Combine(
            Path.GetTempPath(),
            $"ColorVisionPluginRecoveryTests-{Guid.NewGuid():N}");

        public PluginRecoveryBackupServiceTests()
        {
            Directory.CreateDirectory(_tempDirectory);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        [Fact]
        public void VerifiedBackupCapturesManifestCatalogAndOriginalContent()
        {
            string programDirectory = Path.Combine(_tempDirectory, "Install A 100%! & ^");
            string pluginDirectory = CreatePlugin(programDirectory, "third.party", "1.2.3", "old payload");
            string backupRoot = Path.Combine(_tempDirectory, "Backups");
            PluginRecoveryBackupService service = new(backupRoot);

            PluginRecoveryBackupInfo? created = service.CreateVerifiedBackup("third.party", pluginDirectory);

            Assert.NotNull(created);
            Assert.Equal("third.party", created.PluginId);
            Assert.Equal("Third Party", created.PluginName);
            Assert.Equal("1.2.3", created.Version);
            Assert.Equal(4, created.FileCount);
            Assert.True(created.TotalBytes > 0);
            Assert.Equal(64, created.DirectoryHash.Length);
            Assert.Equal(ExitUpdateHandoff.GetInstallationKey(programDirectory), created.InstallationKey);
            Assert.StartsWith(Path.GetFullPath(backupRoot), created.BackupDirectory, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("old payload", File.ReadAllText(Path.Combine(created.PayloadDirectory, "payload.txt")));

            using JsonDocument metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(created.BackupDirectory, "backup.json")));
            Assert.Equal(1, metadata.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.Equal("third.party", metadata.RootElement.GetProperty("PluginId").GetString());
            JsonElement files = metadata.RootElement.GetProperty("Files");
            Assert.Equal(created.FileCount, files.GetArrayLength());
            Assert.Contains(files.EnumerateArray(), file => file.GetProperty("RelativePath").GetString() == "ThirdParty.dll");
            Assert.Equal(64, metadata.RootElement.GetProperty("Manifest").GetProperty("Sha256").GetString()!.Length);

            File.WriteAllText(Path.Combine(pluginDirectory, "payload.txt"), "new payload");
            File.Delete(Path.Combine(pluginDirectory, "obsolete.dll"));
            PluginRecoveryBackupInfo? available = service.GetAvailableBackup("third.party", pluginDirectory);

            Assert.NotNull(available);
            Assert.Equal(created.BackupDirectory, available.BackupDirectory);
            Assert.Equal("old payload", File.ReadAllText(Path.Combine(available.PayloadDirectory, "payload.txt")));
            Assert.True(File.Exists(Path.Combine(available.PayloadDirectory, "obsolete.dll")));
        }

        [Fact]
        public void CurrentVersionBackupIsPreparedOnceAndReused()
        {
            string programDirectory = Path.Combine(_tempDirectory, "PreparedInstall");
            string pluginDirectory = CreatePlugin(programDirectory, "third.party", "1.2.3", "payload");
            PluginRecoveryBackupService service = new(Path.Combine(_tempDirectory, "Backups"));

            PluginRecoveryBackupInfo first = service.EnsureCurrentVersionBackup("third.party", pluginDirectory)!;
            PluginRecoveryBackupInfo second = service.EnsureCurrentVersionBackup("third.party", pluginDirectory)!;

            Assert.Equal(first.BackupDirectory, second.BackupDirectory);
            Assert.Single(Directory.EnumerateDirectories(Path.GetDirectoryName(first.BackupDirectory)!, "*", SearchOption.TopDirectoryOnly));
        }

        [Fact]
        public void UnchangedStartupSkipsBackupAcrossProcessesWithoutOpeningPayloadFiles()
        {
            string pluginDirectory = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "payload");
            string backupRoot = Path.Combine(_tempDirectory, "Backups");
            PluginRecoveryBackupService service = new(backupRoot, "1.4.14.48");
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            PluginRecoveryBackupInfo backup = service.GetAvailableBackup("third.party", pluginDirectory)!;

            using FileStream lockedSource = new(Path.Combine(pluginDirectory, "payload.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using FileStream lockedBackup = new(Path.Combine(backup.PayloadDirectory, "payload.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            PluginRecoveryBackupService restartedService = new(backupRoot, "1.4.14.48");

            Assert.False(restartedService.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            Assert.Single(Directory.EnumerateDirectories(Path.GetDirectoryName(backup.BackupDirectory)!));
        }

        [Theory]
        [InlineData("1.4.14.49", "1.0")]
        [InlineData("1.4.14.48", "2.0")]
        [InlineData("1.4.14.49", "2.0")]
        public void ApplicationOrPluginUpdateCreatesOneNewBackup(string applicationVersion, string pluginVersion)
        {
            string programDirectory = Path.Combine(_tempDirectory, "Install");
            string pluginDirectory = CreatePlugin(programDirectory, "third.party", "1.0", "before update");
            string backupRoot = Path.Combine(_tempDirectory, "Backups");
            PluginRecoveryBackupService service = new(backupRoot, "1.4.14.48");
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));

            CreatePlugin(programDirectory, "third.party", pluginVersion, "after update");
            PluginRecoveryBackupService updatedService = new(backupRoot, applicationVersion);
            Assert.True(updatedService.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            PluginRecoveryBackupInfo backup = updatedService.GetAvailableBackup("third.party", pluginDirectory)!;
            Assert.Equal(applicationVersion, backup.ApplicationVersion);
            Assert.Equal(pluginVersion, backup.Version);
            Assert.Equal("after update", File.ReadAllText(Path.Combine(backup.PayloadDirectory, "payload.txt")));

            PluginRecoveryBackupService restartedService = new(backupRoot, applicationVersion);
            Assert.False(restartedService.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            Assert.Equal(2, Directory.EnumerateDirectories(Path.GetDirectoryName(backup.BackupDirectory)!).Count());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UpdateCapturesLocalChangesWithUnchangedManifestAndKeepsHealthyFallback(bool restart)
        {
            string plugin = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "before");
            string root = Path.Combine(_tempDirectory, "Backups");
            PluginRecoveryBackupService service = new(root, "1.4.14.48");
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(plugin)));
            var healthy = Assert.IsType<PluginRecoveryBackupInfo>(service.GetAvailableBackup("third.party", plugin));
            File.WriteAllText(Path.Combine(plugin, "payload.txt"), "edited");
            File.WriteAllText(Path.Combine(plugin, "local.ini"), "local settings");

            if (restart) service = new PluginRecoveryBackupService(root, "1.4.14.48");
            var archive = Assert.IsType<PluginRecoveryBackupInfo>(service.EnsureCurrentVersionBackup("third.party", plugin));
            Assert.NotEqual(healthy.BackupDirectory, archive.BackupDirectory);
            Assert.False(archive.FromHealthyStartup);
            Assert.Equal("edited", File.ReadAllText(Path.Combine(archive.PayloadDirectory, "payload.txt")));
            Assert.Equal("local settings", File.ReadAllText(Path.Combine(archive.PayloadDirectory, "local.ini")));
            Assert.Equal(healthy.BackupDirectory, service.GetRecoveryBackupCandidate("third.party", plugin)?.BackupDirectory);
            Assert.Equal(archive.BackupDirectory, service.EnsureCurrentVersionBackup("third.party", plugin)?.BackupDirectory);

            File.WriteAllText(Path.Combine(plugin, "payload.txt"), "second");
            var revised = Assert.IsType<PluginRecoveryBackupInfo>(service.EnsureCurrentVersionBackup("third.party", plugin));
            Assert.NotEqual(archive.BackupDirectory, revised.BackupDirectory);
            Assert.Equal("second", File.ReadAllText(Path.Combine(revised.PayloadDirectory, "payload.txt")));
        }

        [Fact]
        public void UpdateRequiresReadableSourceEvenWhenStartupBackupWasJustPrepared()
        {
            string plugin = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "payload");
            var service = new PluginRecoveryBackupService(Path.Combine(_tempDirectory, "Backups"));
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(plugin)));
            var original = Assert.IsType<PluginRecoveryBackupInfo>(service.GetAvailableBackup("third.party", plugin));

            using (File.Open(Path.Combine(plugin, "payload.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => service.EnsureCurrentVersionBackup("third.party", plugin));
            }

            Assert.Equal(original.BackupDirectory, service.EnsureCurrentVersionBackup("third.party", plugin)?.BackupDirectory);
            Assert.Single(service.GetRecoveryBackupChoices("third.party", plugin));
        }

        [Theory]
        [InlineData("backup.json")]
        [InlineData("payload.txt")]
        public void UpdateRechecksPreparedBackupEvenWithoutRestarting(string damagedFile)
        {
            string pluginDirectory = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "payload");
            PluginRecoveryBackupService service = new(Path.Combine(_tempDirectory, "Backups"), "1.4.14.48");
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            var original = Assert.IsType<PluginRecoveryBackupInfo>(service.GetAvailableBackup("third.party", pluginDirectory));
            string root = damagedFile == "backup.json" ? original.BackupDirectory : original.PayloadDirectory;
            File.WriteAllText(Path.Combine(root, damagedFile), "damaged");

            var replacement = Assert.IsType<PluginRecoveryBackupInfo>(service.EnsureCurrentVersionBackup("third.party", pluginDirectory));

            Assert.NotEqual(original.BackupDirectory, replacement.BackupDirectory);
            Assert.True(service.TryReadBackupMetadata(replacement.BackupDirectory, out _));
            Assert.Equal("payload", File.ReadAllText(Path.Combine(replacement.PayloadDirectory, "payload.txt")));
            Assert.Equal("damaged", File.ReadAllText(Path.Combine(root, damagedFile)));
        }

        [Fact]
        public void SkippedStartupDoesNotTreatCorruptCandidateAsVerifiedForUpdate()
        {
            string pluginDirectory = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "payload");
            string backupRoot = Path.Combine(_tempDirectory, "Backups");
            PluginRecoveryBackupService service = new(backupRoot, "1.4.14.48");
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            PluginRecoveryBackupInfo original = service.GetAvailableBackup("third.party", pluginDirectory)!;
            File.WriteAllText(Path.Combine(original.PayloadDirectory, "payload.txt"), "corrupted");

            PluginRecoveryBackupService restartedService = new(backupRoot, "1.4.14.48");
            Assert.False(restartedService.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            Assert.Null(restartedService.GetAvailableBackup("third.party", pluginDirectory));
            PluginRecoveryBackupInfo replacement = restartedService.EnsureCurrentVersionBackup("third.party", pluginDirectory)!;
            Assert.NotEqual(original.BackupDirectory, replacement.BackupDirectory);
            Assert.Equal("payload", File.ReadAllText(Path.Combine(replacement.PayloadDirectory, "payload.txt")));
        }

        [Fact]
        public void LegacyBackupRemainsReadableAndGetsOneApplicationVersionBaseline()
        {
            string pluginDirectory = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "payload");
            string backupRoot = Path.Combine(_tempDirectory, "Backups");
            PluginRecoveryBackupService service = new(backupRoot, "1.4.14.48");
            PluginRecoveryBackupInfo original = service.CreateVerifiedBackup("third.party", pluginDirectory)!;
            string metadataPath = Path.Combine(original.BackupDirectory, "backup.json");
            JsonObject metadata = JsonNode.Parse(File.ReadAllText(metadataPath))!.AsObject();
            Assert.True(metadata.Remove("ApplicationVersion"));
            File.WriteAllText(metadataPath, metadata.ToJsonString());

            PluginRecoveryBackupService restartedService = new(backupRoot, "1.4.14.48");
            Assert.Equal(string.Empty, restartedService.ReadBackupMetadata(original.BackupDirectory).ApplicationVersion);
            Assert.True(restartedService.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            Assert.False(new PluginRecoveryBackupService(backupRoot, "1.4.14.48").TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            Assert.Equal(2, Directory.EnumerateDirectories(Path.GetDirectoryName(original.BackupDirectory)!).Count());
        }

        [Fact]
        public void FailedStartupBackupCanBeRetriedAfterRestart()
        {
            string pluginDirectory = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "payload");
            string backupRoot = Path.Combine(_tempDirectory, "Backups");
            PluginRecoveryBackupService service = new(backupRoot, "1.4.14.48");
            using (FileStream lockedSource = new(Path.Combine(pluginDirectory, "payload.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => service.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
                Assert.Null(service.GetRecoveryBackupCandidate("third.party", pluginDirectory));
            }

            PluginRecoveryBackupService restartedService = new(backupRoot, "1.4.14.48");
            Assert.True(restartedService.TryCreateHealthyStartupBackup(Loaded(pluginDirectory)));
            Assert.NotNull(restartedService.GetAvailableBackup("third.party", pluginDirectory));
        }

        [Fact]
        public void CorruptedBackupIsNotAvailable()
        {
            string programDirectory = Path.Combine(_tempDirectory, "Install");
            string pluginDirectory = CreatePlugin(programDirectory, "third.party", "1.0", "payload");
            PluginRecoveryBackupService service = new(Path.Combine(_tempDirectory, "Backups"));
            PluginRecoveryBackupInfo created = service.CreateVerifiedBackup("third.party", pluginDirectory)!;

            File.WriteAllText(Path.Combine(created.PayloadDirectory, "payload.txt"), "corrupted");

            Assert.Null(service.GetAvailableBackup("third.party", pluginDirectory));
            Assert.NotNull(service.GetRecoveryBackupCandidate("third.party", pluginDirectory));
            Assert.Single(service.GetRecoveryBackupCandidates(programDirectory));
            Assert.False(service.TryReadBackupMetadata(created.BackupDirectory, out _));
            Assert.Throws<InvalidDataException>(() => service.ReadBackupMetadata(created.BackupDirectory));
        }

        [Fact]
        public void RecoveryCandidateReadsMetadataWithoutOpeningPayloadFiles()
        {
            string programDirectory = Path.Combine(_tempDirectory, "FastRecoveryInstall");
            string pluginDirectory = CreatePlugin(programDirectory, "third.party", "1.0", "payload");
            PluginRecoveryBackupService service = new(Path.Combine(_tempDirectory, "Backups"));
            PluginRecoveryBackupInfo created = service.CreateVerifiedBackup("third.party", pluginDirectory)!;

            using FileStream lockedPayload = new(
                Path.Combine(created.PayloadDirectory, "payload.txt"),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);

            Assert.NotNull(service.GetRecoveryBackupCandidate("third.party", pluginDirectory));
            Assert.Single(service.GetRecoveryBackupCandidates(programDirectory));
            Assert.Null(service.GetAvailableBackup("third.party", pluginDirectory));
        }

        [Fact]
        public void BackupLookupIsIsolatedByExactInstallationDirectory()
        {
            string firstProgramDirectory = Path.Combine(_tempDirectory, "Install A");
            string secondProgramDirectory = Path.Combine(_tempDirectory, "Install B");
            string firstPluginDirectory = CreatePlugin(firstProgramDirectory, "third.party", "1.0", "first");
            string secondPluginDirectory = CreatePlugin(secondProgramDirectory, "third.party", "1.0", "second");
            PluginRecoveryBackupService service = new(Path.Combine(_tempDirectory, "Backups"));

            PluginRecoveryBackupInfo created = service.CreateVerifiedBackup("third.party", firstPluginDirectory)!;

            Assert.NotNull(service.GetAvailableBackup("third.party", firstPluginDirectory));
            Assert.Null(service.GetAvailableBackup("third.party", secondPluginDirectory));
            Assert.Single(service.GetAvailableBackups(firstProgramDirectory));
            Assert.Empty(service.GetAvailableBackups(secondProgramDirectory));
            Assert.NotEqual(
                ExitUpdateHandoff.GetInstallationKey(firstProgramDirectory),
                ExitUpdateHandoff.GetInstallationKey(secondProgramDirectory));
            Assert.Contains(created.InstallationKey, created.BackupDirectory, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void RetentionKeepsThreeVerifiedBackupsWithoutDeletingCorruptOrCreatingEntries()
        {
            string programDirectory = Path.Combine(_tempDirectory, "RetentionInstall");
            string pluginDirectory = CreatePlugin(programDirectory, "third.party", "1.0", "payload-1");
            PluginRecoveryBackupService service = new(Path.Combine(_tempDirectory, "Backups"));
            PluginRecoveryBackupInfo corruptBackup = service.CreateVerifiedBackup("third.party", pluginDirectory)!;
            File.WriteAllText(Path.Combine(corruptBackup.PayloadDirectory, "payload.txt"), "corrupted");
            string pluginBackupRoot = Path.GetDirectoryName(corruptBackup.BackupDirectory)!;
            string creatingDirectory = Path.Combine(pluginBackupRoot, "interrupted.creating");
            Directory.CreateDirectory(creatingDirectory);

            var createdValidBackups = new List<PluginRecoveryBackupInfo>();
            for (int index = 2; index <= 6; index++)
            {
                File.WriteAllText(Path.Combine(pluginDirectory, "payload.txt"), $"payload-{index}");
                createdValidBackups.Add(service.CreateVerifiedBackup("third.party", pluginDirectory)!);
            }

            List<string> completedDirectories = Directory
                .EnumerateDirectories(pluginBackupRoot, "*", SearchOption.TopDirectoryOnly)
                .Where(path => !path.EndsWith(".creating", StringComparison.OrdinalIgnoreCase))
                .ToList();
            int validCount = completedDirectories.Count(path => service.TryReadBackupMetadata(path, out _));

            Assert.Equal(3, validCount);
            Assert.True(Directory.Exists(corruptBackup.BackupDirectory));
            Assert.True(Directory.Exists(creatingDirectory));
            Assert.True(Directory.Exists(createdValidBackups[^1].BackupDirectory));
            Assert.Equal(createdValidBackups[^1].BackupDirectory, service.GetAvailableBackup("third.party", pluginDirectory)!.BackupDirectory);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RepositoryManifestCasingAndHistoricalEmptyIdRemainRecoverable(bool useBom)
        {
            var service = new PluginRecoveryBackupService(Path.Combine(_tempDirectory, "Backups"));
            string plugin = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "first");
            File.WriteAllText(Path.Combine(plugin, "manifest.json"),
                """{"Id":"third.party","dllpath":"ThirdParty.dll","version":"1.0"}""", new UTF8Encoding(useBom));
            var saved = service.CreateVerifiedBackup("third.party", plugin)!;
            Assert.Equal("third.party", saved.Manifest!.Id);
            string metadata = Path.Combine(saved.BackupDirectory, "backup.json");
            var contents = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(metadata))!;
            contents["Manifest"]!["Id"] = "";
            File.WriteAllText(metadata, contents.ToJsonString());

            Assert.Equal("third.party", service.GetAvailableBackup("third.party", plugin)?.Manifest?.Id);
            contents["Manifest"]!["Id"] = "other";
            File.WriteAllText(metadata, contents.ToJsonString());
            Assert.Null(service.GetAvailableBackup("third.party", plugin));
        }

        [Fact]
        public void BackupUsesPhysicalFolderAndRejectsAnUnrelatedPluginAtRestore()
        {
            var service = new PluginRecoveryBackupService(Path.Combine(_tempDirectory, "Backups"));
            string folder = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "OldFolder", "1.0", "first");
            string manifest = Path.Combine(folder, "manifest.json");
            File.WriteAllText(manifest, """{"id":"third.party","dllpath":"ThirdParty.dll","version":"1.0"}""");
            var saved = service.CreateVerifiedBackup("third.party", folder);
            Assert.NotNull(saved);
            Assert.Equal(folder, saved.PluginDirectory);
            Assert.Equal(saved.BackupDirectory, service.GetAvailableBackup("third.party", folder)?.BackupDirectory);
            Assert.Throws<InvalidDataException>(() => service.CreateVerifiedBackup("another.plugin", folder));
            string root = Path.GetDirectoryName(folder)!;
            new InstalledPluginTargets(root).CheckRestore("third.party", folder);
            File.WriteAllText(manifest, """{"id":"other.plugin"}""");
            var targets = new InstalledPluginTargets(root);
            Assert.Throws<InvalidDataException>(() => targets.CheckRestore("third.party", folder));
            Assert.Throws<InvalidDataException>(() => targets.Resolve("OldFolder"));
        }

        [Fact]
        public void BackupCreationRejectsPathsOutsideDirectPluginsChild()
        {
            string outsideDirectory = Path.Combine(_tempDirectory, "Outside", "third.party");
            Directory.CreateDirectory(outsideDirectory);
            PluginRecoveryBackupService service = new(Path.Combine(_tempDirectory, "Backups"));

            Assert.Throws<ArgumentException>(() => service.CreateVerifiedBackup("third.party", outsideDirectory));
            Assert.Throws<ArgumentException>(() => service.CreateVerifiedBackup("../other", Path.Combine(_tempDirectory, "Install", "Plugins", "third.party")));
            Assert.Null(service.GetAvailableBackup("third.party", outsideDirectory));
        }

        [Fact]
        public void RestoreBatchUsesSameInstallationDirectorySwapAndSafeHandoff()
        {
            string restoreRoot = Path.Combine(_tempDirectory, "Restore 100%! & ^");
            string programDirectory = Path.Combine(_tempDirectory, "Install 100%! & ^");
            string pluginDirectory = Path.Combine(programDirectory, "Plugins", "third.party");
            string stageDirectory = Path.Combine(restoreRoot, "Plugin");
            string batchPath = Path.Combine(restoreRoot, "update.bat");
            Directory.CreateDirectory(stageDirectory);
            Directory.CreateDirectory(pluginDirectory);
            ExitUpdateHandoffState handoffState = new(
                Path.Combine(restoreRoot, "state", "update.pending"),
                Path.Combine(restoreRoot, "state", "reopen.requested"),
                "0123456789abcdef0123456789abcdef",
                restoreRoot);

            string batch = PluginRecoveryBackupService.CreateRestoreBatch(
                batchPath,
                stageDirectory,
                pluginDirectory,
                programDirectory,
                "ColorVision.exe",
                originalProcessId: 4242,
                handoffState);

            Assert.Contains("ColorVision Plugin Recovery", batch, StringComparison.Ordinal);
            Assert.Contains("\\Plugins\\.ColorVisionRecovery-", batch, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("move /y \"%PLUGIN_TARGET_0%\" \"%PLUGIN_ROLLBACK_0%\"", batch, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("set \"COPY_SOURCE=" + ExternalUpdateBatchScript.EscapeQuotedValue(stageDirectory), batch, StringComparison.Ordinal);
            Assert.Contains("set \"ORIGINAL_PID=4242\"", batch, StringComparison.Ordinal);
            Assert.Contains("call :wait_for_original_process" + Environment.NewLine + "if not \"%ERRORLEVEL%\"==\"0\" exit /b 1", batch, StringComparison.Ordinal);
            Assert.DoesNotContain("taskkill", batch, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("robocopy \"%COPY_SOURCE%\" \"%PLUGIN_TARGET_0%\"", batch, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("enabledelayedexpansion", batch, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(PluginLoadStatus.Failed)]
        [InlineData(PluginLoadStatus.Skipped)]
        [InlineData(PluginLoadStatus.Disabled)]
        [InlineData(PluginLoadStatus.Retired)]
        public void OnlyVerifiedLoadedEntriesQualifyForStartupBackup(PluginLoadStatus status)
        {
            string plugin = CreatePlugin(Path.Combine(_tempDirectory, "Install"), "third.party", "1.0", "valid");
            var service = new PluginRecoveryBackupService(Path.Combine(_tempDirectory, "Backups"));
            var loaded = Loaded(plugin);
            Assert.False(service.TryCreateHealthyStartupBackup(loaded with { Status = status }));
            Assert.False(service.TryCreateHealthyStartupBackup(loaded with { Entry = null }));
            Assert.False(service.TryCreateHealthyStartupBackup(loaded with { Entry = loaded.Entry! with { ModuleVersionId = Guid.NewGuid() } }));
            File.AppendAllText(Path.Combine(plugin, "manifest.json"), " ");
            Assert.False(service.TryCreateHealthyStartupBackup(loaded));
            Assert.Empty(service.GetRecoveryBackupChoices("third.party", plugin));
        }

        [Fact]
        public void MissingEntryAfterLoadCannotPromoteOrHideTheLastWorkingBackup()
        {
            string install = Path.Combine(_tempDirectory, "Install");
            string plugin = CreatePlugin(install, "third.party", "1.0", "valid");
            var service = new PluginRecoveryBackupService(Path.Combine(_tempDirectory, "Backups"));
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(plugin)));
            var first = service.GetRecoveryBackupCandidate("third.party", plugin)!;
            Assert.True(first.FromHealthyStartup);
            Assert.True(first.HasEntry);
            for (int version = 2; version <= 6; version++)
            {
                CreatePlugin(install, "third.party", $"{version}.0", "incomplete");
                var beforeDeletion = Loaded(plugin);
                File.Delete(Path.Combine(plugin, "ThirdParty.dll"));
                Assert.False(service.TryCreateHealthyStartupBackup(beforeDeletion));
                var archive = service.EnsureCurrentVersionBackup("third.party", plugin);
                Assert.NotNull(archive);
                Assert.False(archive.FromHealthyStartup);
                Assert.False(archive.HasEntry);
            }
            Assert.Equal(first.BackupDirectory, Assert.Single(service.GetRecoveryBackupChoices("third.party", plugin)).BackupDirectory);
            Assert.Equal(first.BackupDirectory, service.GetAvailableBackup("third.party", plugin)?.BackupDirectory);
            Assert.Equal(first.BackupDirectory, Assert.Single(service.GetRecoveryBackupCandidates(install)).BackupDirectory);
            Assert.Equal(first.BackupDirectory, Assert.Single(service.GetAvailableBackups(install)).BackupDirectory);
            Assert.Equal(3, Directory.GetDirectories(Path.GetDirectoryName(first.BackupDirectory)!).Length);
        }

        [Fact]
        public void KnownHealthyVersionPrecedesANewerArchiveUntilTheNewEntryActuallyLoads()
        {
            string install = Path.Combine(_tempDirectory, "Install");
            string plugin = CreatePlugin(install, "third.party", "1.0", "valid");
            var service = new PluginRecoveryBackupService(Path.Combine(_tempDirectory, "Backups"));
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(plugin)));
            CreatePlugin(install, "third.party", "2.0", "unknown");
            var archived = service.EnsureCurrentVersionBackup("third.party", plugin)!;
            Assert.False(archived.FromHealthyStartup);
            Assert.Equal("1.0", service.GetRecoveryBackupCandidate("third.party", plugin)?.Version);
            Assert.Equal("1.0", service.GetAvailableBackup("third.party", plugin)?.Version);
            Assert.Equal(new[] { "1.0", "2.0" }, service.GetRecoveryBackupChoices("third.party", plugin).Select(choice => choice.Version));
            Assert.True(service.TryCreateHealthyStartupBackup(Loaded(plugin)));
            Assert.Equal("2.0", service.GetAvailableBackup("third.party", plugin)?.Version);
        }

        private static PluginLoadResult Loaded(string directory)
        {
            PluginInstallation.ReadManifest(Path.Combine(directory, "manifest.json"), out string hash);
            return new PluginLoadResult("third.party", directory, PluginLoadStatus.Loaded)
            {
                Entry = new LoadedPluginEntry(hash, Path.Combine(directory, "ThirdParty.dll"),
                    typeof(FactAttribute).Assembly.ManifestModule.ModuleVersionId)
            };
        }

        private static string CreatePlugin(string programDirectory, string pluginId, string version, string payload)
        {
            string pluginDirectory = Path.Combine(programDirectory, "Plugins", pluginId);
            Directory.CreateDirectory(Path.Combine(pluginDirectory, "nested"));
            File.WriteAllText(
                Path.Combine(pluginDirectory, "manifest.json"),
                $$"""{"id":"{{pluginId}}","name":"Third Party","version":"{{version}}","requires":"1.0","dllpath":"ThirdParty.dll","author":"ColorVision","url":"https://example.invalid","manifest_version":1}""");
            File.Copy(typeof(FactAttribute).Assembly.Location, Path.Combine(pluginDirectory, "ThirdParty.dll"), overwrite: true);
            File.WriteAllText(Path.Combine(pluginDirectory, "payload.txt"), payload);
            File.WriteAllText(Path.Combine(pluginDirectory, "obsolete.dll"), "obsolete");
            return pluginDirectory;
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDirectory))
                Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
