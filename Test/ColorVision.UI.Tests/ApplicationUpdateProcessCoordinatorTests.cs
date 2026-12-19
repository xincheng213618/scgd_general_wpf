using ColorVision.Update;
using System.Diagnostics;
using System.IO;

namespace ColorVision.UI.Tests
{
    public sealed class ApplicationUpdateProcessCoordinatorTests : IDisposable
    {
        private readonly string _rootDirectory = Path.Combine(
            Path.GetTempPath(),
            $"ColorVisionProcessCoordinator-{Guid.NewGuid():N}");
        private readonly List<Process> _processes = new();

        public ApplicationUpdateProcessCoordinatorTests()
        {
            Directory.CreateDirectory(_rootDirectory);
        }

        [Fact]
        public void UpdateRefusesAnyOtherInstanceWithoutTerminatingItOrBlockingAnotherInstallation()
        {
            string probe = $"UpdateProbe{Guid.NewGuid():N}.exe";
            string executable = Path.Combine(_rootDirectory, probe);
            string otherCopy = Path.Combine(Directory.CreateDirectory(Path.Combine(_rootDirectory, "other")).FullName, probe);
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), executable);
            File.Copy(executable, otherCopy);
            Process first = StartProbe(executable);
            Process other = StartProbe(otherCopy);
            ApplicationUpdateProcessCoordinator.EnsureNoOtherApplicationProcesses(executable, first.Id);
            Process second = StartProbe(executable);
            foreach (var (current, peer) in new[] { (first, second), (second, first) })
            {
                var error = Assert.Throws<InvalidOperationException>(() =>
                    ApplicationUpdateProcessCoordinator.EnsureNoOtherApplicationProcesses(executable, current.Id));
                Assert.Contains($"（PID {peer.Id}）", error.Message);
                Assert.False(peer.HasExited);
            }
            Assert.False(other.HasExited);
        }

        [Fact]
        public void KeepsCurrentProcessAndClosesEarlierProcessFromTheSameInstallation()
        {
            string installationA = Path.Combine(_rootDirectory, "InstallationA");
            string installationB = Path.Combine(_rootDirectory, "InstallationB");
            Directory.CreateDirectory(installationA);
            Directory.CreateDirectory(installationB);

            const string executableName = "ColorVisionProcessProbe.exe";
            string executableA = Path.Combine(installationA, executableName);
            string executableB = Path.Combine(installationB, executableName);
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), executableA);
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), executableB);

            Process earlierProcess = StartProbe(executableA);
            Process currentProcess = StartProbe(executableA);
            Process otherInstallationProcess = StartProbe(executableB);
            Assert.True(SpinWait.SpinUntil(
                () => !earlierProcess.HasExited && !currentProcess.HasExited && !otherInstallationProcess.HasExited,
                TimeSpan.FromSeconds(2)));

            int closedCount = ApplicationUpdateProcessCoordinator.CloseOtherApplicationProcesses(
                executableA,
                currentProcess.Id,
                forcedShutdownTimeout: TimeSpan.FromSeconds(5));

            Assert.Equal(1, closedCount);
            Assert.True(earlierProcess.WaitForExit(5000));
            Assert.False(currentProcess.HasExited);
            Assert.False(otherInstallationProcess.HasExited);
        }

        [Fact]
        public void DecliningRecoveryPreservesEarlierProcess()
        {
            string executablePath = Path.Combine(_rootDirectory, "ColorVisionProcessProbe.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), executablePath);
            Process earlierProcess = StartProbe(executablePath);
            Thread.Sleep(100);
            Process currentProcess = StartProbe(executablePath);

            Assert.Throws<OperationCanceledException>(() => ApplicationUpdateProcessCoordinator.CloseEarlierApplicationProcesses(
                executablePath, currentProcess.Id, currentProcess.SessionId, currentProcess.StartTime.ToUniversalTime(),
                gracefulShutdownTimeout: TimeSpan.Zero, requestClose: _ => SingleInstanceCloseRequestResult.TimedOut,
                confirmTermination: _ => false));

            Assert.False(earlierProcess.HasExited);
            Assert.False(currentProcess.HasExited);
        }

        private Process StartProbe(string executablePath)
        {
            Process process = Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = "-t 127.0.0.1",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executablePath)!,
            }) ?? throw new InvalidOperationException($"Failed to start process probe: {executablePath}");
            _processes.Add(process);
            return process;
        }

        public void Dispose()
        {
            foreach (Process process in _processes)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }

            if (Directory.Exists(_rootDirectory))
            {
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    try
                    {
                        Directory.Delete(_rootDirectory, recursive: true);
                        break;
                    }
                    catch (IOException) when (attempt < 19)
                    {
                        Thread.Sleep(100);
                    }
                    catch (UnauthorizedAccessException) when (attempt < 19)
                    {
                        Thread.Sleep(100);
                    }
                }
            }
        }
    }
}
