using ColorVision.Update;
using ColorVision.UI.ServiceHost;
using ColorVision.UI.Plugins;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ColorVision.UI.Tests
{
    public sealed class UpdaterBatchExecutionTests : IDisposable
    {
        private readonly string _rootDirectory = Path.Combine(
            Path.GetTempPath(),
            $"ColorVisionUpdateE2E-{Guid.NewGuid():N}");

        public UpdaterBatchExecutionTests()
        {
            Directory.CreateDirectory(_rootDirectory);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        [Theory]
        [InlineData(936)]
        [InlineData(65001)]
        public async Task SharedBatchWriterHandlesUnicodeRegardlessOfInitialCodePage(int codePage)
        {
            const string marker = "更新验证 Ω 한글.txt";
            File.WriteAllText(Path.Combine(_rootDirectory, marker), "ok");
            string batch = Path.Combine(_rootDirectory, "probe.bat");
            ExternalUpdateBatchScript.Write(batch, ExternalUpdateBatchScript.Create()
                .AppendLine($"if exist \"{marker}\" exit /b 0")
                .AppendLine("exit /b 1").ToString());
            Assert.False(File.ReadAllBytes(batch).AsSpan().StartsWith(Encoding.UTF8.Preamble));
            string driver = Path.Combine(_rootDirectory, "driver.bat");
            File.WriteAllText(driver, $"@chcp {codePage} >nul || exit /b 2\r\n@probe.bat\r\n");

            BatchResult result = await RunBatchAsync(driver, workingDirectory: _rootDirectory);
            Assert.True(result.ExitCode == 0, result.ToString());
        }

        [Fact]
        public async Task OriginalStillRunningAbortsBeforeCopyAndDoesNotLaunchAnotherInstance()
        {
            string root = Path.Combine(_rootDirectory, "wait");
            string stage = Directory.CreateDirectory(Path.Combine(root, "ColorVision")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(_rootDirectory, "timeout target")).FullName;
            File.WriteAllText(Path.Combine(stage, "payload.txt"), "new");
            File.WriteAllText(Path.Combine(target, "payload.txt"), "old");
            string opened = Path.Combine(target, "opened.txt");
            File.WriteAllText(Path.Combine(target, "reopen.cmd"), $"@echo off\r\n>\"{opened}\" echo opened\r\nexit");
            using Process original = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c set /p input=")
            {
                UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true
            })!;
            try
            {
                string batchPath = Path.Combine(root, "update.bat");
                string batch = BuildApplicationBatch(stage, root, target, "reopen.cmd", originalProcessId: original.Id)
                    .Replace("WaitForExit(15000)", "WaitForExit(80)", StringComparison.Ordinal);
                Assert.DoesNotContain("taskkill", batch, StringComparison.OrdinalIgnoreCase);
                ExternalUpdateBatchScript.Write(batchPath, batch);
                var outcome = await RunBatchAsync(batchPath, workingDirectory: root);
                Assert.NotEqual(0, outcome.ExitCode);
                Assert.False(original.HasExited);
                Assert.Equal("old", File.ReadAllText(Path.Combine(target, "payload.txt")));
                Assert.False(File.Exists(opened));
                Assert.Contains("Update cancelled before copying files.", outcome.ToString(), StringComparison.Ordinal);
                Assert.True(await WaitForDirectoryDeletionAsync(root));
            }
            finally
            {
                original.StandardInput.Close();
                await original.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        [Fact]
        public async Task StaleBatchCannotCopyOrClearANewerOwnersMarkerOrReopenRequest()
        {
            string root = Path.Combine(_rootDirectory, "stale");
            string stage = Directory.CreateDirectory(Path.Combine(root, "ColorVision")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(_rootDirectory, "stale target")).FullName;
            File.WriteAllText(Path.Combine(stage, "payload.txt"), "new");
            File.WriteAllText(Path.Combine(target, "payload.txt"), "old");
            string path = Path.Combine(root, "update.bat");
            ExternalUpdateBatchScript.Write(path, BuildApplicationBatch(stage, root, target, "unused.exe", restartApplication: false));
            string marker = Path.Combine(root, "handoff", "update.pending");
            string request = Path.Combine(root, "handoff", "reopen.requested");
            string nextToken = Guid.NewGuid().ToString("N");
            File.WriteAllLines(marker, [nextToken, root, "1"]);
            File.WriteAllText(request, "new request");

            var outcome = await RunBatchAsync(path, new Dictionary<string, string> { ["ERRORLEVEL"] = "0" }, workingDirectory: root);
            Assert.NotEqual(0, outcome.ExitCode);
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "payload.txt")));
            Assert.Equal(nextToken, File.ReadLines(marker).First());
            Assert.Equal("new request", File.ReadAllText(request));
        }

        [Theory]
        [InlineData("delete")]
        [InlineData("recover")]
        [InlineData("snapshot")]
        public async Task MaintenanceBatchCompletesOnlyItsOwnHandoff(string operation)
        {
            string root = Directory.CreateDirectory(Path.Combine(_rootDirectory, "暂存 %CV_SEGMENT% Ω " + operation)).FullName;
            string unrelated = Directory.CreateDirectory(Path.Combine(_rootDirectory, "暂存 unrelated Ω " + operation)).FullName;
            string target = Directory.CreateDirectory(Path.Combine(_rootDirectory, "安装 & 目录")).FullName;
            string plugin = Directory.CreateDirectory(Path.Combine(target, "Plugins", "历史目录")).FullName;
            const string exe = "restart-probe.exe";
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(target, exe));
            string path = Path.Combine(root, "update.bat");
            string sentinel = Path.Combine(target, "untouched.txt");
            File.WriteAllText(sentinel, "unrelated");
            File.WriteAllText(Path.Combine(plugin, "obsolete.txt"), "old");
            var handoff = ExitUpdateHandoff.Prepare(target, root, Path.Combine(_rootDirectory, "state"));
            switch (operation)
            {
                case "delete":
                    PluginUpdater.GenerateDeleteBatchFile(path, [plugin], Path.Combine(target, exe), int.MaxValue, handoff);
                    break;
                case "recover":
                    string stage = Directory.CreateDirectory(Path.Combine(root, "restore")).FullName;
                    File.WriteAllText(Path.Combine(stage, "restored.txt"), "plugin");
                    ExternalUpdateBatchScript.Write(path, PluginRecoveryBackupService.CreateRestoreBatch(
                        path, stage, plugin, target, exe, int.MaxValue, handoff));
                    break;
                case "snapshot":
                    AddServicePackage(root, typeof(ServiceHostProtocol).Assembly.Location, "older");
                    AddServicePackage(target, typeof(System.IO.Compression.ZipFile).Assembly.Location, "newer");
                    File.WriteAllText(Path.Combine(root, "restored.txt"), "application");
                    ExternalUpdateBatchScript.Write(path, ApplicationSnapshotService.CreateRestoreBatch(
                        root, target, exe, int.MaxValue, handoff));
                    break;
            }
            // Use a real executable. START invokes .cmd through an extra unquoted cmd /K
            // which treats the '&' in the installation path as a command separator.
            string originalCommand = "start \"\" /b \"%EXEPATH%\"" + (operation == "delete" ? " -c MenuPluginManager" : "");
            string script = File.ReadAllText(path);
            Assert.Contains(originalCommand, script, StringComparison.Ordinal);
            ExternalUpdateBatchScript.Write(path, script.Replace(originalCommand,
                "start \"\" /b \"%EXEPATH%\" /d /c set COLORVISION_UPDATE_TOKEN", StringComparison.Ordinal));
            File.WriteAllText(handoff.ReopenRequestPath, "requested");
            var outcome = await RunBatchAsync(path, new Dictionary<string, string> { ["CV_SEGMENT"] = "unrelated" }, workingDirectory: root);
            Assert.True(outcome.ExitCode == 0, outcome.ToString());
            Assert.Contains($"COLORVISION_UPDATE_TOKEN={handoff.LaunchToken}", outcome.StandardOutput, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(_rootDirectory, "安装 ^& 目录")));
            Assert.Equal("unrelated", File.ReadAllText(sentinel));
            if (operation == "snapshot")
            {
                Assert.Equal("application", File.ReadAllText(Path.Combine(target, "restored.txt")));
                Assert.Equal("newer", File.ReadAllText(Path.Combine(target, "ServiceHost", "host.txt")));
                Assert.False(File.Exists(Path.Combine(target, "update.bat")));
                Assert.True(File.Exists(Path.Combine(plugin, "obsolete.txt")));
            }
            else if (operation == "recover")
            {
                Assert.Equal("plugin", File.ReadAllText(Path.Combine(plugin, "restored.txt")));
                Assert.False(File.Exists(Path.Combine(plugin, "obsolete.txt")));
            }
            else Assert.False(Directory.Exists(plugin));
            Assert.False(File.Exists(handoff.MarkerPath));
            Assert.False(File.Exists(handoff.ReopenRequestPath));
            Assert.True(await WaitForDirectoryDeletionAsync(root));
            Assert.True(Directory.Exists(unrelated));
        }

        [Fact]
        public async Task ApplicationBatchCopiesFilesAndCleansSpecialCharacterStageDirectory()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Application Update Root %CACHE%!");
            string stageDirectory = Path.Combine(tempRoot, "ColorVision");
            string targetDirectory = Path.Combine(_rootDirectory, "应用目录 Ω %PATH%! & ^");
            Directory.CreateDirectory(stageDirectory);
            Directory.CreateDirectory(Path.Combine(tempRoot, "Packages"));
            Directory.CreateDirectory(targetDirectory);
            File.WriteAllText(Path.Combine(stageDirectory, "payload.txt"), "new");
            File.WriteAllText(Path.Combine(tempRoot, "Packages", "temporary.txt"), "temporary");
            File.WriteAllText(Path.Combine(targetDirectory, "payload.txt"), "old");

            string executableName = CreateProbeExecutable(stageDirectory);
            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(
                batchPath,
                BuildApplicationBatch(stageDirectory, tempRoot, targetDirectory, executableName, restartApplication: false),
                new UTF8Encoding(false));

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.True(
                string.Equals("new", File.ReadAllText(Path.Combine(targetDirectory, "payload.txt")), StringComparison.Ordinal),
                result.ToString());
            Assert.True(File.Exists(Path.Combine(targetDirectory, executableName)));
            Assert.False(File.Exists(Path.Combine(targetDirectory, "update.bat")));
            Assert.False(Directory.Exists(Path.Combine(targetDirectory, "Packages")));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Fact]
        public async Task ApplicationBatchCleansUpdateRootWhenCopyFails()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Failed Update Root");
            string stageDirectory = Path.Combine(tempRoot, "ColorVision");
            string invalidTarget = Path.Combine(_rootDirectory, "Target Is A File");
            Directory.CreateDirectory(stageDirectory);
            File.WriteAllText(Path.Combine(stageDirectory, "payload.txt"), "new");
            File.WriteAllText(invalidTarget, "not a directory");

            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(
                batchPath,
                BuildApplicationBatch(stageDirectory, tempRoot, invalidTarget, "ColorVisionTestProbe.exe", restartApplication: false),
                new UTF8Encoding(false));

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Equal("not a directory", File.ReadAllText(invalidTarget));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CombinedBatchPublishesOneDurableReceiptOnlyAfterSuccessfulReplacement(bool success)
        {
            string tempRoot = Path.Combine(_rootDirectory, "receipt stage %CACHE%! &");
            string stage = Path.Combine(tempRoot, "ColorVision");
            string target = Path.Combine(_rootDirectory, "receipt target");
            string state = Path.Combine(_rootDirectory, "receipt state %CACHE%! &");
            Directory.CreateDirectory(stage);
            string stagedPlugins = Path.Combine(tempRoot, "ManifestPlugins");
            string stagedPlugin = Path.Combine(stagedPlugins, "ProjectKB");
            Directory.CreateDirectory(stagedPlugin);
            File.WriteAllText(Path.Combine(stagedPlugin, "manifest.json"), """{"id":"ProjectKB","version":"1.4.6.32"}""");
            string installedPlugins = Path.Combine(target, "Plugins");
            if (success)
            {
                string installedPlugin = Path.Combine(installedPlugins, "ProjectKB");
                Directory.CreateDirectory(installedPlugin);
                File.WriteAllText(Path.Combine(installedPlugin, "manifest.json"), """{"id":"ProjectKB","version":"1.4.6.31"}""");
            }
            else
                File.WriteAllText(target, "cannot replace a file with a directory");

            string assembly = Path.Combine(stage, "ColorVision.dll");
            File.Copy(typeof(AutoUpdater).Assembly.Location, assembly);
            var handoff = new ExitUpdateHandoffState(Path.Combine(state, "update.pending"), Path.Combine(state, "reopen.requested"),
                Guid.NewGuid().ToString("N"), tempRoot);
            Uri? endpoint = UpdateHistoryDeviceIdentity.TryGetConfiguredHistoryEndpoint(ColorVision.UI.Marketplace.MarketplaceConfig.DefaultServiceBaseUrl);
            InstalledUpdateHistory? installed = InstalledUpdateHistory.Prepare(handoff, endpoint,
                installedPlugins, stagedPlugins, ["ProjectKB"], assembly, new Version(1, 4, 18, 100));
            Assert.NotNull(installed);
            string pending = Path.Combine(state, "PendingInstalls", handoff.LaunchToken + ".json");
            Assert.False(File.Exists(pending));
            File.SetLastWriteTimeUtc(Path.Combine(tempRoot, "installed-update.json"), DateTime.UtcNow.AddMinutes(-1));

            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(batchPath, BuildApplicationBatch(stage, tempRoot, target, "unused.exe", restartApplication: false, installed: installed, handoff: handoff),
                new UTF8Encoding(false));
            DateTime started = DateTime.UtcNow;
            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.Equal(success, result.ExitCode == 0);
            Assert.Equal(success, File.Exists(pending));
            Assert.Equal(!success, File.Exists(Path.Combine(state, "update.incomplete")));
            if (success)
            {
                var receipt = JsonSerializer.Deserialize<PendingInstalledUpdate>(File.ReadAllText(pending));
                Assert.NotNull(receipt);
                Assert.Equal(Guid.ParseExact(handoff.LaunchToken, "N"), receipt.OperationId);
                Assert.Collection(receipt.Components,
                    app => Assert.Equal(("ColorVision", "1.4.18.100"), (app.ComponentId, app.FromVersion)),
                    plugin => Assert.Equal(("ProjectKB", "1.4.6.31", "1.4.6.32"), (plugin.ComponentId, plugin.FromVersion, plugin.ToVersion)));
                Assert.True(File.GetLastWriteTimeUtc(pending) >= started);
            }
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Fact]
        public async Task JournalWriteFailureStopsBeforeFilePreparationAndLeavesExistingDataAlone()
        {
            string state = Path.Combine(_rootDirectory, "state");
            string root = Path.Combine(_rootDirectory, "journal");
            string stage = Directory.CreateDirectory(Path.Combine(root, "ColorVision")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(_rootDirectory, "target")).FullName;
            File.WriteAllText(Path.Combine(stage, "payload.txt"), "new");
            File.WriteAllText(Path.Combine(target, "payload.txt"), "old");
            var handoff = ExitUpdateHandoff.Prepare(target, root, state);
            string blocked = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(handoff.MarkerPath)!, "update.incomplete")).FullName;
            File.WriteAllText(Path.Combine(blocked, "keep.txt"), "unrelated");
            string path = Path.Combine(root, "update.bat");
            ExternalUpdateBatchScript.Write(path, BuildApplicationBatch(stage, root, target, "unused.exe", restartApplication: false, handoff: handoff));

            var result = await RunBatchAsync(path, workingDirectory: root);

            Assert.Equal(1, result.ExitCode);
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "payload.txt")));
            Assert.Equal("unrelated", File.ReadAllText(Path.Combine(blocked, "keep.txt")));
            Assert.Single(Directory.EnumerateFileSystemEntries(blocked));
            Assert.False(File.Exists(handoff.MarkerPath));
            Assert.True(await WaitForDirectoryDeletionAsync(root));
        }

        [Fact]
        public void UnreadableJournalDoesNotBreakStartupOrGetDiscarded()
        {
            string state = Path.Combine(_rootDirectory, "state");
            string target = Path.Combine(_rootDirectory, "target");
            string directory = Directory.CreateDirectory(Path.Combine(state, ExitUpdateHandoff.GetInstallationKey(target))).FullName;
            string path = Path.Combine(directory, "update.incomplete");
            foreach (string text in new[] { "", "CopyingFiles\n{", "SwitchingPlugins\n{}", "Unknown\n{}" })
            {
                File.WriteAllText(path, text);
                Assert.Null(ApplicationUpdateJournal.Read(target, state));
                ApplicationUpdateJournal.Acknowledge(target, Guid.NewGuid(), state);
                Assert.Equal(text, File.ReadAllText(path));
            }
        }

        [Theory]
        [InlineData(ApplicationUpdatePhase.CopyingFiles)]
        [InlineData(ApplicationUpdatePhase.SwitchingPlugins)]
        [InlineData(ApplicationUpdatePhase.PluginsReverted)]
        [InlineData(ApplicationUpdatePhase.PluginRollbackFailed)]
        public async Task InterruptedCombinedUpdateRetainsTheLastDiskPhase(ApplicationUpdatePhase expected)
        {
            string state = Path.Combine(_rootDirectory, "状态 Ω %PATH%! & ^");
            string root = Path.Combine(_rootDirectory, "组合更新 Ω %PATH%! & ^");
            string stage = Directory.CreateDirectory(Path.Combine(root, "ColorVision")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(_rootDirectory, "旧版本 Ω %PATH%! & ^")).FullName;
            var handoff = ExitUpdateHandoff.Prepare(target, root, state);
            File.WriteAllText(Path.Combine(stage, "application.txt"), "new host");
            File.WriteAllText(Path.Combine(target, "application.txt"), "old host");
            foreach (string id in new[] { "alpha", "beta" })
            {
                string source = Directory.CreateDirectory(Path.Combine(root, "ManifestPlugins", id)).FullName;
                string live = Directory.CreateDirectory(Path.Combine(target, "Plugins", id)).FullName;
                File.WriteAllText(Path.Combine(source, "manifest.json"), $$"""{"id":"{{id}}","version":"2.0"}""");
                File.WriteAllText(Path.Combine(source, "payload.txt"), "new");
                File.WriteAllText(Path.Combine(live, "payload.txt"), "old");
            }

            string path = Path.Combine(root, "update.bat");
            string batch = BuildApplicationBatch(stage, root, target, "unused.exe", restartApplication: false, handoff: handoff);
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(handoff.MarkerPath)!, "update.incomplete")));
            bool crash = expected is ApplicationUpdatePhase.CopyingFiles or ApplicationUpdatePhase.SwitchingPlugins;
            if (crash)
            {
                // Simulate a stopped updater with no chance to release its marker or execute its failure handler.
                string command = expected == ApplicationUpdatePhase.CopyingFiles
                    ? "call :copy_application_files" : "call :copy_complete_directory";
                Assert.Contains(command, batch);
                batch = batch.Replace(command, "exit /b 77", StringComparison.Ordinal);
            }
            else
            {
                // Lose the second payload after the first directory has switched. Exercise real reverse moves.
                const string second = "move /y \"%PLUGIN_TRANSACTION_ROOT%\\incoming\\1\"";
                Assert.Contains(second, batch);
                batch = batch.Replace(second, "move /y \"%PLUGIN_TRANSACTION_ROOT%\\missing\"", StringComparison.Ordinal);
                if (expected == ApplicationUpdatePhase.PluginRollbackFailed)
                {
                    const string undo = "move /y \"%PLUGIN_ROLLBACK_0%\"";
                    Assert.Contains(undo, batch);
                    batch = batch.Replace(undo, "move /y \"%PLUGIN_ROLLBACK_0%\\absent\"", StringComparison.Ordinal);
                }
            }

            ExternalUpdateBatchScript.Write(path, batch);
            var result = await RunBatchAsync(path, workingDirectory: root);
            string log = File.ReadAllText(Path.Combine(Path.GetDirectoryName(handoff.MarkerPath)!, "update.log"));
            Assert.True(result.ExitCode == (crash ? 77 : 1), result + Environment.NewLine + log);
            Assert.Equal(expected == ApplicationUpdatePhase.CopyingFiles ? "old host" : "new host",
                File.ReadAllText(Path.Combine(target, "application.txt")));
            if (crash)
            {
                Assert.Null(ApplicationUpdateJournal.Read(target, state)); // The simulated PID is still alive.
                File.WriteAllLines(handoff.MarkerPath, [handoff.LaunchToken, root, "999999"]);
            }
            else
            {
                Assert.True(await WaitForDirectoryDeletionAsync(root));
                Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Plugins", "beta", "payload.txt")));
                string first = Path.Combine(target, "Plugins", "alpha", "payload.txt");
                if (expected == ApplicationUpdatePhase.PluginsReverted)
                    Assert.Equal("old", File.ReadAllText(first));
                else
                {
                    Assert.False(File.Exists(first));
                    string retained = Assert.Single(Directory.EnumerateDirectories(Path.Combine(target, "Plugins"), ".ColorVisionUpdate-*"));
                    Assert.Equal("old", File.ReadAllText(Path.Combine(retained, "rollback", "0", "payload.txt")));
                }
            }

            Assert.Null(ApplicationUpdateJournal.Read(target + "-other", state));
            var pending = Assert.IsType<InterruptedApplicationUpdate>(ApplicationUpdateJournal.Read(target, state));
            Assert.Equal(expected, pending.Phase);
            Assert.Equal(Guid.ParseExact(handoff.LaunchToken, "N"), pending.Intent.OperationId);
            Assert.Equal(new Version(1, 2), pending.Intent.FromVersion);
            Assert.Equal(new Version(1, 3), pending.Intent.TargetVersion);
            Assert.Equal("2.0", pending.Intent.Plugins["alpha"]);
            Assert.Equal(2, pending.Intent.Plugins.Count);
            Assert.True(pending.Intent.IncludesApplication);
            ApplicationUpdateJournal.Acknowledge(target, Guid.NewGuid(), state);
            Assert.NotNull(ApplicationUpdateJournal.Read(target, state));
            ApplicationUpdateJournal.Acknowledge(target, pending.Intent.OperationId, state);
            Assert.Null(ApplicationUpdateJournal.Read(target, state));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(handoff.MarkerPath)!, "update.last-interrupted")));
        }

        [Fact]
        public async Task ApplicationBatchReplacesDllHeldByThumbnailHostWithoutChangingItsOpenStream()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Locked DLL Update %CACHE%! & ^");
            string stage = Path.Combine(tempRoot, "ColorVision");
            string target = Path.Combine(_rootDirectory, "Locked DLL Target %PATH%! & ^");
            Directory.CreateDirectory(stage);
            Directory.CreateDirectory(target);
            string destination = Path.Combine(target, "ColorVision.FileIO.dll");
            File.WriteAllText(destination, "old-library");
            File.WriteAllText(Path.Combine(stage, "ColorVision.FileIO.dll"), "new-library-with-cache");
            using FileStream thumbnailReader = new(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(batchPath, BuildApplicationBatch(stage, tempRoot, target, "unused.exe", restartApplication: false), new UTF8Encoding(false));

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Equal("new-library-with-cache", File.ReadAllText(destination));
            using StreamReader reader = new(thumbnailReader);
            Assert.Equal("old-library", reader.ReadToEnd());
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Fact]
        public async Task ApplicationBatchReplacesDllMappedAsAnImageAndKeepsExistingModuleUsable()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Mapped DLL Update");
            string stage = Path.Combine(tempRoot, "ColorVision");
            string target = Path.Combine(_rootDirectory, "Mapped DLL Target");
            Directory.CreateDirectory(stage);
            Directory.CreateDirectory(target);
            string destination = Path.Combine(target, "ColorVision.FileIO.dll");
            byte[] original = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "version.dll"));
            byte[] replacement = [.. original, 1, 2, 3, 4]; // A valid PE with a different overlay.
            File.WriteAllBytes(destination, original);
            File.WriteAllBytes(Path.Combine(stage, "ColorVision.FileIO.dll"), replacement);
            IntPtr module = NativeLibrary.Load(destination);
            try
            {
                string batchPath = Path.Combine(tempRoot, "update.bat");
                File.WriteAllText(batchPath, BuildApplicationBatch(stage, tempRoot, target, "unused.exe", restartApplication: false), new UTF8Encoding(false));
                BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);
                Assert.True(result.ExitCode == 0, result.ToString());
                Assert.Equal(replacement, File.ReadAllBytes(destination));
                Assert.NotEqual(IntPtr.Zero, NativeLibrary.GetExport(module, "GetFileVersionInfoW"));
                Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
            }
            finally { NativeLibrary.Free(module); }
        }

        [Fact]
        public async Task ApplicationBatchKeepsIdenticalLockedDllAndUpdatesOtherFiles()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Identical DLL Update");
            string stage = Path.Combine(tempRoot, "ColorVision");
            string target = Path.Combine(_rootDirectory, "Identical DLL Target");
            Directory.CreateDirectory(stage);
            Directory.CreateDirectory(target);
            string destination = Path.Combine(target, "ColorVision.FileIO.dll");
            File.WriteAllText(destination, "unchanged-library");
            File.WriteAllText(Path.Combine(stage, "ColorVision.FileIO.dll"), "unchanged-library");
            File.WriteAllText(Path.Combine(target, "payload.txt"), "old");
            File.WriteAllText(Path.Combine(stage, "payload.txt"), "new");
            using FileStream locked = new(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(batchPath, BuildApplicationBatch(stage, tempRoot, target, "unused.exe", restartApplication: false), new UTF8Encoding(false));

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Equal("unchanged-library", File.ReadAllText(destination));
            Assert.Equal("new", File.ReadAllText(Path.Combine(target, "payload.txt")));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Fact]
        public async Task ApplicationBatchPreservesAutomaticRestartWhenUnrelatedLockCannotBeReleased()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Unmovable DLL Update");
            string stage = Path.Combine(tempRoot, "ColorVision");
            string target = Path.Combine(_rootDirectory, "Unmovable DLL Target");
            string handoff = Path.Combine(tempRoot, "handoff");
            Directory.CreateDirectory(stage);
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(handoff);
            File.WriteAllText(Path.Combine(target, "payload.txt"), "old");
            File.WriteAllText(Path.Combine(stage, "payload.txt"), "new");
            string destination = Path.Combine(target, "ColorVision.FileIO.dll");
            File.WriteAllText(destination, "old-library");
            File.WriteAllText(Path.Combine(stage, "ColorVision.FileIO.dll"), "new-library-with-cache");
            using FileStream locked = new(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            string opened = Path.Combine(target, "opened.txt");
            File.WriteAllText(Path.Combine(target, "reopen.cmd"), $"@echo off{Environment.NewLine}>\"{opened}\" echo opened{Environment.NewLine}exit");
            File.WriteAllText(Path.Combine(handoff, "reopen.requested"), "requested");
            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(batchPath, BuildApplicationBatch(stage, tempRoot, target, "reopen.cmd", restartApplication: true), new UTF8Encoding(false));

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Equal("old-library", File.ReadAllText(destination));
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "payload.txt")));
            Assert.True(await WaitForFileAsync(opened), result.ToString());
            Assert.False(File.Exists(Path.Combine(handoff, "update.pending")));
            Assert.False(File.Exists(Path.Combine(handoff, "reopen.requested")));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Fact]
        public void ApplicationBatchRetriesTransientCopyLocksAndLogsRobocopyDetails()
        {
            string batch = BuildApplicationBatch(
                Path.Combine(_rootDirectory, "Retry Stage"),
                Path.Combine(_rootDirectory, "Retry Root"),
                Path.Combine(_rootDirectory, "Retry Target"),
                "ColorVisionTestProbe.exe",
                restartApplication: false);

            Assert.Contains("/R:10 /W:1 >\"%ROBOCOPY_LOG%\" 2>&1", batch, StringComparison.Ordinal);
            Assert.Contains("type \"%ROBOCOPY_LOG%\" >>\"%UPDATE_LOG%\"", batch, StringComparison.Ordinal);
            Assert.Contains("Application file copy failed with robocopy exit code %ROBOCOPY_EXIT%.", batch, StringComparison.Ordinal);
            Assert.DoesNotContain("/XF ColorVision.ShellExtension* /NFL", batch, StringComparison.Ordinal);
        }

        [Fact]
        public async Task PluginBatchCopiesPluginAndCleansSpecialCharacterStageDirectory()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Plugin Stage");
            string stageRoot = Path.Combine(tempRoot, "ColorVision");
            string stagedPluginDirectory = Path.Combine(stageRoot, "Plugins", "third.party");
            string targetDirectory = Path.Combine(_rootDirectory, "插件目标 Ω %PATH%! & ^");
            Directory.CreateDirectory(stagedPluginDirectory);
            Directory.CreateDirectory(targetDirectory);
            File.WriteAllText(Path.Combine(stagedPluginDirectory, "payload.txt"), "plugin");

            string executableName = CreateProbeExecutable(targetDirectory);
            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(batchPath, string.Empty);
            ExitUpdateHandoffState handoffState = ExitUpdateHandoff.Prepare(targetDirectory, tempRoot, Path.Combine(_rootDirectory, "PluginState"));
            PluginUpdater.GenerateBatchFile(batchPath, targetDirectory, executableName, int.MaxValue, handoffState,
                manifestPluginIds: [], restartArguments: null, legacyStageDirectory: Path.Combine(stageRoot, "Plugins"));
            ShortenBatchFileWaits(batchPath);

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Equal("plugin", File.ReadAllText(Path.Combine(targetDirectory, "Plugins", "third.party", "payload.txt")));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Theory]
        [InlineData("third.party")]
        [InlineData("历史目录 Ω")]
        public async Task ManifestPluginBatchReplacesWholeDirectoryAndPreservesOtherPlugins(string installationFolder)
        {
            string tempRoot = Path.Combine(_rootDirectory, "Manifest Plugin Stage %CACHE%!");
            string stagedPluginDirectory = Path.Combine(tempRoot, "ColorVision", "Plugins", "third.party");
            string targetDirectory = Path.Combine(_rootDirectory, "Manifest Plugin Target %PATH%! & ^");
            string targetPluginDirectory = Path.Combine(targetDirectory, "Plugins", installationFolder);
            string otherPluginDirectory = Path.Combine(targetDirectory, "Plugins", "other.plugin");
            Directory.CreateDirectory(stagedPluginDirectory);
            Directory.CreateDirectory(targetPluginDirectory);
            Directory.CreateDirectory(otherPluginDirectory);
            File.WriteAllText(Path.Combine(targetPluginDirectory, "manifest.json"), """{"id":"third.party","dllpath":"ThirdParty.dll"}""");
            File.WriteAllText(Path.Combine(stagedPluginDirectory, "manifest.json"), """{"id":"third.party","dllpath":"ThirdParty.dll"}""");
            File.WriteAllText(Path.Combine(stagedPluginDirectory, "ThirdParty.dll"), "new");
            File.WriteAllText(Path.Combine(stagedPluginDirectory, "payload.txt"), "new");
            File.WriteAllText(Path.Combine(targetPluginDirectory, "payload.txt"), "old");
            File.WriteAllText(Path.Combine(targetPluginDirectory, "obsolete.dll"), "obsolete");
            File.WriteAllText(Path.Combine(otherPluginDirectory, "keep.dll"), "keep");

            string executableName = CreateProbeExecutable(targetDirectory);
            string batchPath = Path.Combine(tempRoot, "update.bat");
            Directory.CreateDirectory(tempRoot);
            File.WriteAllText(batchPath, string.Empty);
            ExitUpdateHandoffState handoffState = ExitUpdateHandoff.Prepare(
                targetDirectory,
                tempRoot,
                Path.Combine(_rootDirectory, "ManifestPluginState"));
            PluginUpdater.GenerateBatchFile(
                batchPath,
                targetDirectory,
                executableName,
                int.MaxValue,
                handoffState,
                restartArguments: null,
                manifestPluginIds: ["third.party"],
                legacyStageDirectory: null);
            ShortenBatchFileWaits(batchPath);

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.True(result.ExitCode == 0, result.ToString());
            if (installationFolder != "third.party")
                Assert.False(Directory.Exists(Path.Combine(targetDirectory, "Plugins", "third.party")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(targetPluginDirectory, "payload.txt")));
            Assert.False(File.Exists(Path.Combine(targetPluginDirectory, "obsolete.dll")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(otherPluginDirectory, "keep.dll")));
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(targetDirectory, "Plugins"), ".ColorVisionUpdate-*"));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Theory]
        [InlineData("directory")]
        [InlineData("file")]
        [InlineData("transaction")]
        public async Task PluginSwitchLeavesUnexpectedOccupantsAndTheirContentsAlone(string conflict)
        {
            string state = Path.Combine(_rootDirectory, "state");
            string root = Path.Combine(_rootDirectory, "switch");
            string stage = Directory.CreateDirectory(Path.Combine(root, "ColorVision")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(_rootDirectory, "target")).FullName;
            string plugins = Path.Combine(target, "Plugins");
            string source = Directory.CreateDirectory(Path.Combine(root, "ManifestPlugins", "alpha")).FullName;
            string live = Path.Combine(plugins, "alpha");
            Directory.CreateDirectory(plugins);
            File.WriteAllText(Path.Combine(stage, "application.txt"), "new");
            File.WriteAllText(Path.Combine(source, "payload.txt"), "new");
            if (conflict == "directory")
            {
                Directory.CreateDirectory(live);
                File.WriteAllText(Path.Combine(live, "payload.txt"), "old");
            }
            var handoff = ExitUpdateHandoff.Prepare(target, root, state);
            string batch = BuildApplicationBatch(stage, root, target, "unused.exe", restartApplication: false, handoff: handoff);
            string unexpected = Path.Combine(live, "keep.txt");
            switch (conflict)
            {
                case "directory":
                    // Occupy the name between moving the old directory away and moving the replacement in.
                    const string label = ":combined_plugin_transaction_no_target_0";
                    Assert.Contains(label, batch);
                    batch = batch.Replace(label, label + "\r\nmkdir \"%PLUGIN_TARGET_0%\"\r\n>\"%PLUGIN_TARGET_0%\\keep.txt\" echo unrelated", StringComparison.Ordinal);
                    break;
                case "file":
                    unexpected = live;
                    File.WriteAllText(live, "unrelated");
                    break;
                case "transaction":
                    const string start = "set \"PLUGIN_TRANSACTION_ROOT=";
                    string assignment = Assert.Single(batch.Split('\n'), line => line.StartsWith(start, StringComparison.Ordinal));
                    string directory = assignment[start.Length..].TrimEnd('\r', '"');
                    Assert.Equal(Path.GetFullPath(plugins), Path.GetDirectoryName(Path.GetFullPath(directory)));
                    Directory.CreateDirectory(directory);
                    unexpected = Path.Combine(directory, "keep.txt");
                    File.WriteAllText(unexpected, "unrelated");
                    break;
            }

            string path = Path.Combine(root, "update.bat");
            ExternalUpdateBatchScript.Write(path, batch);
            var result = await RunBatchAsync(path, workingDirectory: root);
            Assert.Equal(1, result.ExitCode);
            Assert.Equal("unrelated", File.ReadAllText(unexpected).Trim());
            if (conflict == "directory")
            {
                Assert.Equal(ApplicationUpdatePhase.PluginRollbackFailed, ApplicationUpdateJournal.Read(target, state)?.Phase);
                string retained = Assert.Single(Directory.EnumerateDirectories(plugins, ".ColorVisionUpdate-*"));
                Assert.Equal("old", File.ReadAllText(Path.Combine(retained, "rollback", "0", "payload.txt")));
                Assert.Equal("new", File.ReadAllText(Path.Combine(retained, "incoming", "0", "payload.txt")));
                Assert.Single(Directory.EnumerateFileSystemEntries(live));
            }
            Assert.True(await WaitForDirectoryDeletionAsync(root));
        }

        [Fact]
        public async Task LegacyPluginBatchPreservesPluginsRelativeOverlayLayout()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Legacy Plugin Stage");
            string legacyStage = Path.Combine(tempRoot, "LegacyOverlay");
            string stagedPluginDirectory = Path.Combine(legacyStage, "LegacyPlugin");
            string targetDirectory = Path.Combine(_rootDirectory, "Legacy Plugin Target");
            Directory.CreateDirectory(stagedPluginDirectory);
            Directory.CreateDirectory(targetDirectory);
            File.WriteAllText(Path.Combine(stagedPluginDirectory, "payload.txt"), "legacy");

            string executableName = CreateProbeExecutable(targetDirectory);
            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(batchPath, string.Empty);
            ExitUpdateHandoffState handoffState = ExitUpdateHandoff.Prepare(
                targetDirectory,
                tempRoot,
                Path.Combine(_rootDirectory, "LegacyPluginState"));
            PluginUpdater.GenerateBatchFile(
                batchPath,
                targetDirectory,
                executableName,
                int.MaxValue,
                handoffState,
                restartArguments: null,
                manifestPluginIds: Array.Empty<string>(),
                legacyStageDirectory: legacyStage);
            ShortenBatchFileWaits(batchPath);

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Equal("legacy", File.ReadAllText(Path.Combine(targetDirectory, "Plugins", "LegacyPlugin", "payload.txt")));
            Assert.False(Directory.Exists(Path.Combine(targetDirectory, "LegacyPlugin")));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Fact]
        public async Task CombinedApplicationBatchAppliesManifestPluginsAsDirectoryTransactions()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Combined Update Root %CACHE%!");
            string stageDirectory = Path.Combine(tempRoot, "ColorVision");
            string manifestPluginStage = Path.Combine(tempRoot, "ManifestPlugins", "third.party");
            string targetDirectory = Path.Combine(_rootDirectory, "Combined Target %PATH%! & ^");
            string targetPluginDirectory = Path.Combine(targetDirectory, "Plugins", "third.party");
            string otherPluginDirectory = Path.Combine(targetDirectory, "Plugins", "other.plugin");
            Directory.CreateDirectory(stageDirectory);
            Directory.CreateDirectory(manifestPluginStage);
            Directory.CreateDirectory(targetPluginDirectory);
            Directory.CreateDirectory(otherPluginDirectory);
            File.WriteAllText(Path.Combine(stageDirectory, "application.txt"), "updated");
            File.WriteAllText(Path.Combine(manifestPluginStage, "payload.txt"), "new plugin");
            File.WriteAllText(Path.Combine(targetPluginDirectory, "payload.txt"), "old plugin");
            File.WriteAllText(Path.Combine(targetPluginDirectory, "obsolete.dll"), "obsolete");
            File.WriteAllText(Path.Combine(otherPluginDirectory, "keep.dll"), "keep");

            string executableName = CreateProbeExecutable(stageDirectory);
            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(
                batchPath,
                BuildApplicationBatch(stageDirectory, tempRoot, targetDirectory, executableName, restartApplication: false),
                new UTF8Encoding(false));

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Equal("updated", File.ReadAllText(Path.Combine(targetDirectory, "application.txt")));
            Assert.Equal("new plugin", File.ReadAllText(Path.Combine(targetPluginDirectory, "payload.txt")));
            Assert.False(File.Exists(Path.Combine(targetPluginDirectory, "obsolete.dll")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(otherPluginDirectory, "keep.dll")));
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(targetDirectory, "Plugins"), ".ColorVisionUpdate-*"));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        [Fact]
        public void ElevatedApplicationBatchRepairsMissingServiceHostWithoutAclRewrite()
        {
            string batch = BuildApplicationBatch(
                @"C:\Update Root %PATH%! & ^\ColorVision",
                @"C:\Update Root %PATH%! & ^",
                @"D:\ColorVision Portable",
                "ColorVision.exe",
                repairServiceHost: true);

            Assert.Contains("set \"REPAIR_SERVICE_HOST=1\"", batch, StringComparison.Ordinal);
            Assert.Contains(":repair_service_host", batch, StringComparison.Ordinal);
            Assert.Contains("sc.exe create", batch, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("sc.exe config", batch, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("%ProgramData%\\ColorVision\\ServiceHost", batch, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("install.log", batch, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("icacls", batch, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ExitUpdateBatchDoesNotRestartApplication()
        {
            string batch = BuildApplicationBatch(
                @"C:\Update Root\ColorVision",
                @"C:\Update Root",
                @"D:\ColorVision",
                "ColorVision.exe",
                restartApplication: false);

            Assert.Contains("set \"RESTART_APPLICATION=0\"", batch, StringComparison.Ordinal);
            Assert.Contains("if \"%ERRORLEVEL%\"==\"10\" start \"\" /b \"%EXEPATH%\"", batch, StringComparison.Ordinal);
            Assert.DoesNotContain("taskkill /f /im", batch, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ExitUpdateBatchOnlyTargetsOriginalProcess()
        {
            string batch = BuildApplicationBatch(
                @"C:\Update Root\ColorVision",
                @"C:\Update Root",
                @"D:\ColorVision",
                "ColorVision.exe",
                restartApplication: false,
                originalProcessId: 4242);

            Assert.Contains("set \"ORIGINAL_PID=4242\"", batch, StringComparison.Ordinal);
            Assert.Contains("GetProcessById([int]$env:ORIGINAL_PID)", batch, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("WaitForExit(15000)", batch, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("tasklist", batch, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("call :wait_for_original_process" + Environment.NewLine + "if not \"%ERRORLEVEL%\"==\"0\" exit /b 1", batch, StringComparison.Ordinal);
            Assert.DoesNotContain("taskkill", batch, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Waiting for original application process to exit.", batch, StringComparison.Ordinal);
            Assert.Contains("Original application process exited normally.", batch, StringComparison.Ordinal);
            Assert.Contains("Update cancelled before copying files.", batch, StringComparison.Ordinal);
        }

        [Fact]
        public void ExitUpdateBatchPropagatesScanProtectionIdToRestartedApplication()
        {
            const string protectionId = "0123456789abcdef0123456789abcdef";
            string batch = BuildApplicationBatch(
                @"C:\Update Root\ColorVision",
                @"C:\Update Root",
                @"D:\ColorVision",
                "ColorVision.exe",
                scanProtectionId: protectionId);

            Assert.Contains(
                $"set \"{ApplicationUpdateScanProtection.ProtectionIdEnvironmentVariable}={protectionId}\"",
                batch,
                StringComparison.Ordinal);
        }

        [Fact]
        public async Task ExitUpdateBatchReopensApplicationWhenLaunchWasRequested()
        {
            string tempRoot = Path.Combine(_rootDirectory, "Requested Reopen Root");
            string stageDirectory = Path.Combine(tempRoot, "ColorVision");
            string targetDirectory = Path.Combine(_rootDirectory, "Requested Reopen Target");
            string handoffDirectory = Path.Combine(tempRoot, "handoff");
            string openedMarkerPath = Path.Combine(targetDirectory, "opened.txt");
            Directory.CreateDirectory(stageDirectory);
            Directory.CreateDirectory(targetDirectory);
            Directory.CreateDirectory(handoffDirectory);
            File.WriteAllText(Path.Combine(stageDirectory, "payload.txt"), "updated");

            const string executableName = "reopen.cmd";
            File.WriteAllText(
                Path.Combine(targetDirectory, executableName),
                $"@echo off{Environment.NewLine}>\"{openedMarkerPath}\" echo opened{Environment.NewLine}exit",
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(handoffDirectory, "reopen.requested"), "requested");

            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(
                batchPath,
                BuildApplicationBatch(stageDirectory, tempRoot, targetDirectory, executableName, restartApplication: false),
                new UTF8Encoding(false));

            BatchResult result = await RunBatchAsync(batchPath, workingDirectory: tempRoot);

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.True(await WaitForFileAsync(openedMarkerPath), result.ToString());
        }

        private static string AddServicePackage(string directory, string binary, string contents)
        {
            string host = Directory.CreateDirectory(Path.Combine(directory, "ServiceHost")).FullName;
            File.Copy(binary, Path.Combine(host, ServiceHostProtocol.ExecutableName));
            File.WriteAllText(Path.Combine(host, "host.txt"), contents);
            return host;
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public void UpdateExcludesAnOlderServiceBeforeSelfUpdateAndElevatedRepair(bool newerBundle, bool newerInstalled)
        {
            string root = Directory.CreateDirectory(Path.Combine(_rootDirectory, "update")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(root, "ColorVision")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(_rootDirectory, "target")).FullName;
            string old = typeof(ServiceHostProtocol).Assembly.Location;
            string newer = typeof(System.IO.Compression.ZipFile).Assembly.Location;
            string incoming = AddServicePackage(stage, old, "incoming");
            string current = AddServicePackage(target, newerBundle ? newer : old, "current");
            string installed = AddServicePackage(Path.Combine(_rootDirectory, "machine"), newerInstalled ? newer : old, "installed");
            File.WriteAllText(Path.Combine(stage, "main.txt"), "old application");

            bool preserve = newerBundle || newerInstalled;
            Assert.Equal(preserve ? null : incoming, AutoUpdater.PrepareServiceHostPackage(root, target, installed));
            Assert.Equal(!preserve, Directory.Exists(incoming));
            Assert.Equal("current", File.ReadAllText(Path.Combine(current, "host.txt")));
            Assert.Equal("installed", File.ReadAllText(Path.Combine(installed, "host.txt")));
            Assert.Equal("old application", File.ReadAllText(Path.Combine(stage, "main.txt")));
        }

        [Fact]
        public void NewerApplicationStillStagesAServiceUpgrade()
        {
            string stage = Directory.CreateDirectory(Path.Combine(_rootDirectory, "ColorVision")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(_rootDirectory, "program")).FullName;
            string installed = AddServicePackage(target, typeof(ServiceHostProtocol).Assembly.Location, "old");
            string newer = AddServicePackage(stage, typeof(System.IO.Compression.ZipFile).Assembly.Location, "new");
            Assert.Equal(newer, AutoUpdater.PrepareServiceHostPackage(_rootDirectory, target, installed));
            Assert.Equal("new", File.ReadAllText(Path.Combine(newer, "host.txt")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ServiceHostRepairBatchCopiesMissingServiceButPreservesAnInterveningUpgrade(bool newerAlreadyInstalled)
        {
            string tempRoot = Path.Combine(_rootDirectory, "Repair Update Root");
            string stageDirectory = Path.Combine(tempRoot, "ColorVision");
            string servicePackageDirectory = Path.Combine(stageDirectory, "ServiceHost");
            string targetDirectory = Path.Combine(_rootDirectory, "Repair Target");
            string fakeProgramData = Path.Combine(_rootDirectory, "ProgramData");
            string fakeTools = Path.Combine(_rootDirectory, "Fake Tools");
            Directory.CreateDirectory(servicePackageDirectory);
            Directory.CreateDirectory(targetDirectory);
            Directory.CreateDirectory(fakeTools);
            File.WriteAllText(Path.Combine(stageDirectory, "payload.txt"), "updated");
            AddServicePackage(stageDirectory, typeof(ServiceHostProtocol).Assembly.Location, "incoming");
            if (newerAlreadyInstalled)
                AddServicePackage(Path.Combine(fakeProgramData, "ColorVision"), typeof(System.IO.Compression.ZipFile).Assembly.Location, "newer");
            File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(fakeTools, "sc.exe"));

            string executableName = CreateProbeExecutable(stageDirectory);
            string batchPath = Path.Combine(tempRoot, "update.bat");
            File.WriteAllText(
                batchPath,
                BuildApplicationBatch(stageDirectory, tempRoot, targetDirectory, executableName, repairServiceHost: true),
                new UTF8Encoding(false));

            BatchResult result = await RunBatchAsync(batchPath, new Dictionary<string, string>
            {
                ["ProgramData"] = fakeProgramData,
                ["PATH"] = fakeTools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            }, tempRoot);

            string installedServiceHost = Path.Combine(fakeProgramData, "ColorVision", "ServiceHost", "ColorVisionServiceHost.exe");
            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Equal("updated", File.ReadAllText(Path.Combine(targetDirectory, "payload.txt")));
            Assert.True(File.Exists(installedServiceHost), result.ToString());
            string hostDirectory = Path.GetDirectoryName(installedServiceHost)!;
            Assert.Equal(newerAlreadyInstalled ? "newer" : "incoming", File.ReadAllText(Path.Combine(hostDirectory, "host.txt")));
            Assert.Equal(!newerAlreadyInstalled, File.Exists(Path.Combine(hostDirectory, "install.log")));
            Assert.False(File.Exists(Path.Combine(targetDirectory, "update.bat")));
            Assert.True(await WaitForDirectoryDeletionAsync(tempRoot));
        }

        private string BuildApplicationBatch(
            string stageDirectory,
            string cleanupDirectory,
            string targetDirectory,
            string executableName,
            bool repairServiceHost = false,
            bool restartApplication = true,
            int originalProcessId = 999999,
            string? scanProtectionId = null,
            InstalledUpdateHistory? installed = null,
            ExitUpdateHandoffState? handoff = null)
        {
            MethodInfo method = typeof(AutoUpdater).GetMethod(
                "CreateIncrementalUpdateBatch",
                BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new MissingMethodException(typeof(AutoUpdater).FullName, "CreateIncrementalUpdateBatch");

            ExitUpdateHandoffState handoffState = handoff ?? new(
                Path.Combine(cleanupDirectory, "handoff", "update.pending"),
                Path.Combine(cleanupDirectory, "handoff", "reopen.requested"),
                "0123456789abcdef0123456789abcdef",
                cleanupDirectory);
            // Model an activated handoff only inside the isolated test root. Other callers only inspect the generated text.
            if (Path.GetFullPath(cleanupDirectory).StartsWith(_rootDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(cleanupDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(handoffState.MarkerPath)!);
                string plugins = Path.Combine(cleanupDirectory, "ManifestPlugins");
                ApplicationUpdateJournal.Prepare(handoffState, new Version(1, 2), new Version(1, 3), true, plugins,
                    Directory.Exists(plugins) ? Directory.GetDirectories(plugins).Select(dir => Path.GetFileName(dir)!).ToArray() : []);
                File.WriteAllLines(handoffState.MarkerPath, [handoffState.LaunchToken, cleanupDirectory, Environment.ProcessId.ToString()]);
            }
            return ShortenBatchWaits((string)method.Invoke(null, [
                stageDirectory,
                cleanupDirectory,
                targetDirectory,
                executableName,
                originalProcessId,
                handoffState,
                repairServiceHost,
                restartApplication,
                scanProtectionId,
                installed])!);
        }

        // Keep the production cleanup delay: its detached process must outlive the parent batch.
        private static string ShortenBatchWaits(string batch) => batch
            .Replace("ping -n 2 127.0.0.1", "ping -n 1 127.0.0.1", StringComparison.Ordinal)
            .Replace("call :schedule_cleanup", "if exist \"%UPDATE_LOG%\" type \"%UPDATE_LOG%\"" + Environment.NewLine + "call :schedule_cleanup", StringComparison.Ordinal);

        private static void ShortenBatchFileWaits(string batchPath)
        {
            string batch = File.ReadAllText(batchPath);
            ExternalUpdateBatchScript.Write(batchPath, ShortenBatchWaits(batch));
        }

        private static string CreateProbeExecutable(string directory)
        {
            string executableName = $"CVProbe{Guid.NewGuid():N}"[..19] + ".exe";
            File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(directory, executableName));
            return executableName;
        }

        private static async Task<BatchResult> RunBatchAsync(
            string batchPath,
            IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null)
        {
            ProcessStartInfo startInfo = new("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Arguments = "/d /s /c \"\"%COLORVISION_TEST_BATCH%\"\"",
            };
            if (!string.IsNullOrWhiteSpace(workingDirectory))
                startInfo.WorkingDirectory = workingDirectory;
            startInfo.Environment["COLORVISION_TEST_BATCH"] = batchPath;
            if (environment != null)
            {
                foreach ((string name, string value) in environment)
                    startInfo.Environment[name] = value;
            }

            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start update batch: {batchPath}");
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
            Task<string> standardError = process.StandardError.ReadToEndAsync();

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException($"Timed out running test batch {batchPath}: {await standardOutput} {await standardError}");
            }
            return new BatchResult(process.ExitCode, await standardOutput, await standardError);
        }

        private static async Task<bool> WaitForDirectoryDeletionAsync(string directory)
        {
            for (int attempt = 0; attempt < 60; attempt++)
            {
                if (!Directory.Exists(directory))
                    return true;
                await Task.Delay(200);
            }

            return !Directory.Exists(directory);
        }

        private static async Task<bool> WaitForFileAsync(string filePath)
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                if (File.Exists(filePath))
                    return true;
                await Task.Delay(100);
            }

            return File.Exists(filePath);
        }

        public void Dispose()
        {
            if (Directory.Exists(_rootDirectory))
                Directory.Delete(_rootDirectory, recursive: true);
        }

        private sealed record BatchResult(int ExitCode, string StandardOutput, string StandardError)
        {
            public override string ToString() => $"Exit code: {ExitCode}{Environment.NewLine}stdout:{Environment.NewLine}{StandardOutput}{Environment.NewLine}stderr:{Environment.NewLine}{StandardError}";
        }
    }
}
