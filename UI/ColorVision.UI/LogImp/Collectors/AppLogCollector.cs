using log4net;
using log4net.Appender;
using log4net.Repository.Hierarchy;
using System.IO;

namespace ColorVision.UI.LogImp
{
    /// <summary>
    /// Collects the local log4net application log files for the feedback system.
    /// </summary>
    public class AppLogCollector : IFeedbackLogCollector, IFeedbackLogTimeRangeCollector, IFeedbackDiagnosticCleanupSource
    {
        private const string EntryPrefix = "AppLogs/";
        public const string TruncatedEntryPrefix = EntryPrefix + "Tails/";
        private const int MaxFileBytes = 50 * 1024 * 1024;
        private static readonly ILog log = LogManager.GetLogger(typeof(AppLogCollector));

        public string Name => "Application Logs";
        public string Description => "ColorVision UI runtime logs";
        public int Order => 0;
        public int RecentDays { get; set; } = 7;
        public string? LogDirectory => GetLogDirectory();

        public IEnumerable<(string EntryPath, string FilePath)> CollectFiles() =>
            CopyLogFiles(GetRecentApplicationLogFiles(LogDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                AppDomain.CurrentDomain.BaseDirectory, RecentDays, DateTime.UtcNow));

        internal static IReadOnlyList<(string EntryPath, string FilePath)> CopyLogFiles(
            IReadOnlyList<(string EntryPath, FileInfo File)> files)
        {
            var results = new List<(string, string)>(files.Count);
            foreach (var (entryPath, file) in files)
            {
                string tempCopy = Path.Combine(Path.GetTempPath(), $"ColorVision_AppLog_{Guid.NewGuid():N}.log");
                try
                {
                    using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    long length = input.Length;
                    bool truncated = length > MaxFileBytes;
                    if (truncated)
                    {
                        input.Position = length - MaxFileBytes;
                        // A UTF-8 log tail can begin inside a multibyte character.
                        for (int i = 0; i < 3; i++)
                        {
                            int value = input.ReadByte();
                            if (value < 0)
                                throw new EndOfStreamException();
                            if ((value & 0xC0) == 0x80)
                                continue;
                            input.Position--;
                            break;
                        }
                    }

                    using (var output = new FileStream(tempCopy, FileMode.CreateNew, FileAccess.Write))
                    {
                        int remaining = (int)(length - input.Position);
                        byte[] buffer = new byte[Math.Min(81920, remaining)];
                        while (remaining > 0)
                        {
                            int count = Math.Min(buffer.Length, remaining);
                            input.ReadExactly(buffer, 0, count);
                            output.Write(buffer, 0, count);
                            remaining -= count;
                        }
                    }
                    string collectedEntry = truncated ? TruncatedEntryPrefix + entryPath[EntryPrefix.Length..] : entryPath;
                    results.Add((collectedEntry, tempCopy));
                }
                catch (Exception ex)
                {
                    log.Debug($"Could not collect app log file {file.FullName}: {ex.Message}");
                    try { File.Delete(tempCopy); }
                    catch (Exception cleanupError)
                    {
                        log.Debug($"Could not remove temporary app log copy: {cleanupError.Message}");
                    }
                }
            }

            return results;
        }

        public IEnumerable<string> GetHistoricalDiagnosticFiles(DateTime preserveFromUtc)
        {
            return GetHistoricalApplicationLogFiles(
                    LogDirectory,
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    AppDomain.CurrentDomain.BaseDirectory,
                    preserveFromUtc)
                .Select(file => file.FullName);
        }

        internal static IReadOnlyList<(string EntryPath, FileInfo File)> GetRecentApplicationLogFiles(
            string? currentLogDirectory, string applicationDataDirectory, string applicationDirectory, int recentDays, DateTime utcNow)
        {
            (string Source, string? Directory)[] directories =
            [
                ("AppData", Path.Combine(applicationDataDirectory, "ColorVision", "Log")),
                ("Installation", Path.Combine(applicationDirectory, "log")),
                ("Current", currentLogDirectory),
            ];
            var results = new List<(string, FileInfo)>();
            var collectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (source, directory) in directories)
            {
                if (string.IsNullOrWhiteSpace(directory))
                    continue;

                string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                if (!collectedDirectories.Add(fullDirectory) || !Directory.Exists(fullDirectory))
                    continue;

                foreach (FileInfo file in GetRecentLogFiles(fullDirectory, recentDays, utcNow))
                    results.Add(($"{EntryPrefix}{source}/{file.Name}", file));
            }

            return results;
        }

        internal static IReadOnlyList<FileInfo> GetRecentLogFiles(string logDir, int recentDays, DateTime utcNow)
        {
            try
            {
                DateTime cutoffUtc = utcNow.AddDays(-Math.Max(1, recentDays));
                return new DirectoryInfo(logDir)
                    .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                    .Where(file => file.LastWriteTimeUtc >= cutoffUtc)
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .ToList();
            }
            catch (Exception ex)
            {
                log.Debug($"Could not enumerate app log directory {logDir}: {ex.Message}");
                return Array.Empty<FileInfo>();
            }
        }

        internal static IReadOnlyList<FileInfo> GetHistoricalApplicationLogFiles(
            string? currentLogDirectory,
            string applicationDataDirectory,
            string applicationDirectory,
            DateTime preserveFromUtc)
        {
            string? currentFullDirectory = string.IsNullOrWhiteSpace(currentLogDirectory)
                ? null
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentLogDirectory));
            string[] directories =
            [
                Path.Combine(applicationDataDirectory, "ColorVision", "Log"),
                Path.Combine(applicationDirectory, "log"),
                currentLogDirectory ?? string.Empty,
            ];
            var results = new List<FileInfo>();
            var visitedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string directory in directories)
            {
                if (string.IsNullOrWhiteSpace(directory))
                    continue;

                try
                {
                    string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                    if (!visitedDirectories.Add(fullDirectory) || !Directory.Exists(fullDirectory))
                        continue;

                    List<FileInfo> files = new DirectoryInfo(fullDirectory)
                        .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                        .OrderByDescending(file => file.LastWriteTimeUtc)
                        .ToList();
                    FileInfo? activeFile = string.Equals(fullDirectory, currentFullDirectory, StringComparison.OrdinalIgnoreCase)
                        ? files.FirstOrDefault()
                        : null;
                    results.AddRange(files.Where(file =>
                        file.LastWriteTimeUtc < preserveFromUtc
                        && !string.Equals(file.FullName, activeFile?.FullName, StringComparison.OrdinalIgnoreCase)));
                }
                catch (Exception ex)
                {
                    log.Debug($"Could not enumerate historical app logs in {directory}: {ex.Message}");
                }
            }

            return results;
        }

        private static string? GetLogDirectory()
        {
            var hierarchy = (Hierarchy)LogManager.GetRepository();
            var fileAppender = hierarchy.Root.Appenders.OfType<FileAppender>().FirstOrDefault();
            if (fileAppender?.File != null)
                return Path.GetDirectoryName(Path.GetFullPath(fileAppender.File));
            return null;
        }
    }
}
