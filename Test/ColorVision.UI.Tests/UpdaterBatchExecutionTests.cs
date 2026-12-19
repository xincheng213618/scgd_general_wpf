using ColorVision.Update;
using ColorVision.UI.Plugins;
using System.Diagnostics;
using System.IO;
using System.Text;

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
