using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.Update
{
    public sealed record ExitUpdateHandoffState(
        string MarkerPath,
        string ReopenRequestPath,
        string LaunchToken,
        string UpdateRoot);

    /// <summary>
    /// Coordinates application launches while an external update batch is replacing files.
    /// </summary>
    public static class ExitUpdateHandoff
    {
        public const string LaunchTokenEnvironmentVariable = "COLORVISION_UPDATE_TOKEN";
        private static readonly TimeSpan MaximumMarkerAge = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan MaximumPreparationAge = TimeSpan.FromMinutes(5);

        public static ExitUpdateHandoffState Prepare(
            string programDirectory,
            string updateRoot,
            string? stateRootOverride = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(programDirectory);
            ArgumentException.ThrowIfNullOrWhiteSpace(updateRoot);

            (string markerPath, string reopenRequestPath) = GetStatePaths(programDirectory, stateRootOverride);
            Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
            return WithMarkerLock(markerPath, () =>
            {
                if (TryReadActiveMarker(markerPath, reopenRequestPath, out _))
                    throw new InvalidOperationException("此安装目录已有更新正在进行，请稍后重试。");
                TryDeleteFile(reopenRequestPath);

                string launchToken = Guid.NewGuid().ToString("N");
                ExitUpdateHandoffState state = new(
                    markerPath,
                    reopenRequestPath,
                    launchToken,
                    Path.GetFullPath(updateRoot));
                WriteMarker(state, updaterProcessId: 0);
                return state;
            });
        }

        public static bool TryActivate(ExitUpdateHandoffState state, int updaterProcessId)
        {
            try
            {
                return WithMarkerLock(state.MarkerPath, () =>
                {
                    if (updaterProcessId <= 0 || !OwnsMarker(state))
                        return false;
                    WriteMarker(state, updaterProcessId);
                    return true;
                });
            }
            catch
            {
                return false;
            }
        }

        public static bool TryDeferLaunchForActiveUpdate(string programDirectory)
        {
            return TryDeferLaunchForActiveUpdate(programDirectory, requestReopen: true);
        }

        public static bool TryDeferLaunchForActiveUpdate(string programDirectory, bool requestReopen) =>
            TryDeferLaunchForActiveUpdate(programDirectory, Environment.GetEnvironmentVariable(LaunchTokenEnvironmentVariable),
                stateRootOverride: null, requestReopen);

        internal static bool TryDeferLaunchForActiveUpdate(
            string programDirectory,
            string? launchToken,
            string? stateRootOverride,
            bool requestReopen)
        {
            (string markerPath, string reopenRequestPath) = GetStatePaths(programDirectory, stateRootOverride);
            return ReadMarkerState(markerPath, () =>
            {
                if (!TryReadActiveMarker(markerPath, reopenRequestPath, out string[] markerLines))
                    return false;

                if (markerLines.Length > 0 && !string.IsNullOrWhiteSpace(launchToken) &&
                    string.Equals(launchToken, markerLines[0], StringComparison.Ordinal))
                {
                    Environment.SetEnvironmentVariable(LaunchTokenEnvironmentVariable, null);
                    Clear(markerPath, reopenRequestPath);
                    return false;
                }

                if (!requestReopen) return true;

                try
                {
                    File.WriteAllText(reopenRequestPath, DateTime.UtcNow.ToString("O"), new UTF8Encoding(false));
                    return true;
                }
                catch
                {
                    // A failed notification must not authorize a second launch during installation.
                    return true;
                }
            });
        }

        public static bool IsUpdateActive(string programDirectory)
        {
            return IsUpdateActive(programDirectory, stateRootOverride: null);
        }

        /// <summary>Checks all installations without clearing markers or requesting a reopen. Unknown state stays protected.</summary>
        public static bool HasActiveUpdateForCleanup(string? stateRootOverride = null)
        {
            string stateRoot = stateRootOverride ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "UpdateState");
            try
            {
                try
                {
                    if ((File.GetAttributes(stateRoot) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                foreach (string directory in Directory.EnumerateDirectories(stateRoot))
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                        return true;
                    string markerPath = Path.Combine(directory, "update.pending");
                    try
                    {
                        if ((File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0)
                            return true;
                    }
                    catch (FileNotFoundException) { continue; }
                    catch (DirectoryNotFoundException) { continue; }
                    string[] lines = File.ReadAllLines(markerPath);
                    if (lines.Length < 3 || !int.TryParse(lines[2], out int processId))
                        return true;
                    if (processId > 0 && IsUpdaterRunning(processId, ReadProcessStartTime(lines)))
                        return true;
                    if (processId <= 0 && DateTime.UtcNow - File.GetLastWriteTimeUtc(markerPath) <= MaximumPreparationAge)
                        return true;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        internal static bool IsUpdateActive(string programDirectory, string? stateRootOverride)
        {
            (string markerPath, string reopenRequestPath) = GetStatePaths(programDirectory, stateRootOverride);
            return ReadMarkerState(markerPath, () => TryReadActiveMarker(markerPath, reopenRequestPath, out _));
        }

        private static bool TryReadActiveMarker(
            string markerPath,
            string reopenRequestPath,
            out string[] markerLines)
        {
            markerLines = Array.Empty<string>();
            if (!File.Exists(markerPath))
                return false;

            try
            {
                markerLines = File.ReadAllLines(markerPath);
                if (markerLines.Length < 2 ||
                    string.IsNullOrWhiteSpace(markerLines[0]) ||
                    string.IsNullOrWhiteSpace(markerLines[1]))
                {
                    Clear(markerPath, reopenRequestPath);
                    markerLines = Array.Empty<string>();
                    return false;
                }

                DateTime markerTimeUtc = File.GetLastWriteTimeUtc(markerPath);
                TimeSpan markerAge = DateTime.UtcNow - markerTimeUtc;
                string updateRoot = markerLines[1];
                int updaterProcessId = markerLines.Length >= 3 && int.TryParse(markerLines[2], out int parsedProcessId)
                    ? parsedProcessId
                    : 0;
                long startTime = ReadProcessStartTime(markerLines);
                // A known process instance can own a large copy longer than the old 15-minute lease.
                // Keep the age limit for older markers that only contain a potentially reused PID.
                bool markerIsActive = updaterProcessId > 0 && startTime > 0
                    ? IsUpdaterRunning(updaterProcessId, startTime)
                    : markerAge >= TimeSpan.FromMinutes(-1) && File.Exists(Path.Combine(updateRoot, "update.bat")) &&
                      (updaterProcessId <= 0
                          ? markerAge <= MaximumPreparationAge
                          : markerAge <= MaximumMarkerAge && IsUpdaterRunning(updaterProcessId, 0));
                if (markerIsActive)
                    return true;

                Clear(markerPath, reopenRequestPath);
                markerLines = Array.Empty<string>();
                return false;
            }
            catch
            {
                // The owner may be replacing the file. Keep an unreadable marker protected.
                markerLines = Array.Empty<string>();
                return File.Exists(markerPath);
            }
        }

        private static bool ReadMarkerState(string markerPath, Func<bool> read)
        {
            try { return WithMarkerLock(markerPath, read); }
            catch (Exception ex) when (ex is TimeoutException or UnauthorizedAccessException or IOException)
            {
                // A busy owner must not crash the launching application or lose its marker.
                return File.Exists(markerPath);
            }
        }

        internal static string GetMarkerMutexName(string markerPath) =>
            @"Global\ColorVision.UpdateState." + GetInstallationKey(markerPath);

        // Serialize read/check/replace, including stale-marker removal. Never hold this lock
        // across an installer launch, elevation prompt or application shutdown.
        private static T WithMarkerLock<T>(string markerPath, Func<T> action)
        {
            using Mutex mutex = new(false, GetMarkerMutexName(markerPath));
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("等待更新交接状态超时。");
            }
            catch (AbandonedMutexException) { }
            try { return action(); }
            finally { mutex.ReleaseMutex(); }
        }

        // Journal inspection and acknowledgement must not race a new updater or consume a live operation.
        internal static void WithIdleStateFile(string programDirectory, string? stateRootOverride, string fileName, Action<string> action)
        {
            (string markerPath, string reopenRequestPath) = GetStatePaths(programDirectory, stateRootOverride);
            string path = Path.Combine(Path.GetDirectoryName(markerPath)!, fileName);
            if (!File.Exists(path)) return;
            WithMarkerLock(markerPath, () =>
            {
                if (File.Exists(path) && !TryReadActiveMarker(markerPath, reopenRequestPath, out _))
                    action(path);
                return true;
            });
        }

        private static bool OwnsMarker(ExitUpdateHandoffState state) =>
            File.Exists(state.MarkerPath) && string.Equals(File.ReadLines(state.MarkerPath).FirstOrDefault(), state.LaunchToken, StringComparison.Ordinal);

        private static void WriteMarker(ExitUpdateHandoffState state, int updaterProcessId)
        {
            string temporaryMarkerPath = state.MarkerPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllLines(
                    temporaryMarkerPath,
                    [state.LaunchToken, state.UpdateRoot, updaterProcessId.ToString(), GetProcessStartTime(updaterProcessId).ToString()],
                    new UTF8Encoding(false));
                File.Move(temporaryMarkerPath, state.MarkerPath, overwrite: updaterProcessId > 0);
            }
            finally
            {
                TryDeleteFile(temporaryMarkerPath);
            }
        }

        private static long ReadProcessStartTime(string[] lines) =>
            lines.Length >= 4 && long.TryParse(lines[3], out long start) && start > 0 ? start : 0;

        private static long GetProcessStartTime(int processId)
        {
            if (processId <= 0) return 0;
            try
            {
                using Process process = Process.GetProcessById(processId);
                return process.StartTime.ToFileTimeUtc();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return 0;
            }
        }

        private static bool IsUpdaterRunning(int processId, long expectedStart)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                return !process.HasExited && (expectedStart == 0 || process.StartTime.ToFileTimeUtc() == expectedStart);
            }
            catch (ArgumentException) { return false; }
            // Other inspection failures propagate to the caller's conservative marker handling.
        }

        public static Process Start(ExitUpdateHandoffState state, ProcessStartInfo startInfo)
        {
            Process? process = null;
            try
            {
                if (!WithMarkerLock(state.MarkerPath, () => OwnsMarker(state)))
                    throw new InvalidOperationException("更新已失效，请重新检查更新。");
                process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start external update process.");
                if (!TryActivate(state, process.Id))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }

                    throw new InvalidOperationException("Failed to activate external update handoff.");
                }

                return process;
            }
            catch
            {
                process?.Dispose();
                Clear(state);
                throw;
            }
        }

        public static void Clear(ExitUpdateHandoffState? state)
        {
            if (state == null) return;
            try
            {
                WithMarkerLock(state.MarkerPath, () =>
                {
                    if (OwnsMarker(state))
                        Clear(state.MarkerPath, state.ReopenRequestPath);
                    return true;
                });
            }
            catch
            {
                // Best effort only. An abandoned handoff expires on the next launch.
            }
        }

        private static void Clear(string markerPath, string reopenRequestPath)
        {
            TryDeleteFile(markerPath);
            TryDeleteFile(reopenRequestPath);
        }

        private static (string MarkerPath, string ReopenRequestPath) GetStatePaths(
            string programDirectory,
            string? stateRootOverride)
        {
            string installationKey = GetInstallationKey(programDirectory);
            string stateRoot = stateRootOverride ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ColorVision",
                "UpdateState");
            string stateDirectory = Path.Combine(stateRoot, installationKey);
            return (
                Path.Combine(stateDirectory, "update.pending"),
                Path.Combine(stateDirectory, "reopen.requested"));
        }

        public static string GetInstallationKey(string programDirectory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(programDirectory);
            string normalizedProgramDirectory = Path.GetFullPath(programDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
            return Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(normalizedProgramDirectory)))[..16];
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // A stale marker has a bounded lifetime and is retried on the next launch.
            }
        }
    }
}
