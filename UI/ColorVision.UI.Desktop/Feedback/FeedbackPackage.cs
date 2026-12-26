using log4net;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace ColorVision.UI.Desktop.Feedback
{
    internal enum FeedbackCollectionWarning
    {
        None,
        Error,
        Partial,
        UnknownStatus
    }

    internal sealed record FeedbackPackageFile(string EntryPath, long Length, FeedbackCollectionWarning Warning)
    {
        public bool HasWarning => Warning != FeedbackCollectionWarning.None;
    }

    internal sealed record FeedbackPackageSource(string Name, IReadOnlyList<FeedbackPackageFile> Files, int Skipped, bool Interrupted)
    {
        public bool HasWarning => Interrupted || Skipped > 0 || Files.Any(file => file.HasWarning);
    }

    /// <summary>Local review of the finished ZIP. No new data or source paths are added to the upload.</summary>
    internal sealed record FeedbackPackage(string? ZipPath, DateTimeOffset CollectedAtUtc, IReadOnlyList<FeedbackPackageSource> Sources)
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(FeedbackPackage));

        internal int TotalFiles => Sources.Sum(source => source.Files.Count);
        internal int WarningCount => Sources.Count(source => source.HasWarning);
        internal int EmptyCount => Sources.Count(source => source.Files.Count == 0 && !source.HasWarning);

        // Optional sources can return no files or only a status report alongside other usable data.
        internal bool RequiresReview => ZipPath == null || Sources.Any(source => source.Interrupted || source.Skipped > 0)
            || Sources.SelectMany(source => source.Files).All(file => file.HasWarning);

        internal static FeedbackPackage Create(IReadOnlyList<IFeedbackLogCollector> collectors, IProgress<string> progress)
        {
            string zipPath = Path.Combine(Path.GetTempPath(), $"ColorVision_Diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.zip");
            var collectedFiles = new List<string>();
            var usedEntryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var results = new List<(string Name, List<string> Entries, int Skipped, bool Interrupted)>();

            try
            {
                using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    foreach (var collector in collectors)
                    {
                        var names = new List<string>();
                        int skipped = 0;
                        bool interrupted = false;
                        progress.Report(collector.Name);
                        try
                        {
                            foreach (var (entryPath, filePath) in collector.CollectFiles())
                            {
                                try
                                {
                                    if (!File.Exists(filePath))
                                    {
                                        skipped++;
                                        continue;
                                    }

                                    collectedFiles.Add(filePath);
                                    string safeEntryPath = NormalizeZipEntryPath(entryPath, Path.GetFileName(filePath));
                                    safeEntryPath = EnsureUniqueEntryPath(safeEntryPath, usedEntryPaths);
                                    CompressionLevel compression = string.Equals(Path.GetExtension(filePath), ".dmp", StringComparison.OrdinalIgnoreCase)
                                        ? CompressionLevel.SmallestSize : CompressionLevel.Optimal;
                                    zip.CreateEntryFromFile(filePath, safeEntryPath, compression);
                                    names.Add(safeEntryPath);
                                }
                                catch (Exception ex)
                                {
                                    skipped++;
                                    log.Debug($"Could not add {entryPath} from {collector.Name}: {ex.Message}");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            interrupted = true;
                            log.Debug($"Collector '{collector.Name}' failed: {ex.Message}");
                        }
                        results.Add((collector.Name, names, skipped, interrupted));
                    }
                }

                var collectedAt = DateTimeOffset.UtcNow;
                var sources = new List<FeedbackPackageSource>();
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    // A write can fail after creating a partial ZIP entry. Never send an unreported entry.
                    if (zip.Entries.Count != results.Sum(result => result.Entries.Count))
                        throw new InvalidDataException(Properties.Resources.FeedbackPackageIncomplete);
                    foreach (var result in results)
                    {
                        var files = new List<FeedbackPackageFile>(result.Entries.Count);
                        foreach (string name in result.Entries)
                        {
                            var entry = zip.GetEntry(name) ?? throw new InvalidDataException(Properties.Resources.FeedbackPackageIncomplete);
                            files.Add(new(name, entry.Length, ReadCollectionWarning(entry)));
                        }
                        sources.Add(new(result.Name, files, result.Skipped, result.Interrupted));
                    }
                }
                if (sources.Any(source => source.Files.Count > 0))
                    return new(zipPath, collectedAt, sources);

                TryDeleteFile(zipPath);
                return new(null, collectedAt, sources);
            }
            catch
            {
                TryDeleteFile(zipPath);
                throw;
            }
            finally
            {
                CleanupCollectedFiles(collectedFiles);
            }
        }

        private static FeedbackCollectionWarning ReadCollectionWarning(ZipArchiveEntry entry)
        {
            if (entry.Name.Equals("collection-error.txt", StringComparison.OrdinalIgnoreCase)
                || entry.Name.EndsWith(".collection-error.txt", StringComparison.OrdinalIgnoreCase))
                return FeedbackCollectionWarning.Error;
            if (!entry.FullName.Equals("Database/CameraCaptureTiming.json", StringComparison.OrdinalIgnoreCase)
                && !(entry.FullName.StartsWith("Database/", StringComparison.OrdinalIgnoreCase)
                     && entry.Name.EndsWith(".export.json", StringComparison.OrdinalIgnoreCase)))
                return FeedbackCollectionWarning.None;

            // These exports put Status before their potentially very large rows. Never load the body for a preview.
            using var stream = entry.Open();
            Span<byte> header = stackalloc byte[4096];
            int bytes = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            var json = header[..bytes];
            if (json.StartsWith(System.Text.Encoding.UTF8.Preamble))
                json = json[System.Text.Encoding.UTF8.Preamble.Length..];
            try
            {
                var reader = new Utf8JsonReader(json, isFinalBlock: false, default);
                while (reader.Read())
                {
                    if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("Status"))
                        continue;
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                        break;
                    return reader.GetString() switch
                    {
                        "ok" => FeedbackCollectionWarning.None,
                        "error" => FeedbackCollectionWarning.Error,
                        "partial" => FeedbackCollectionWarning.Partial,
                        _ => FeedbackCollectionWarning.UnknownStatus
                    };
                }
            }
            catch (JsonException) { }
            return FeedbackCollectionWarning.UnknownStatus;
        }

        private static string NormalizeZipEntryPath(string entryPath, string fallbackFileName)
        {
            string normalized = string.IsNullOrWhiteSpace(entryPath) || Path.IsPathRooted(entryPath)
                ? fallbackFileName
                : entryPath.Replace('\\', '/').Trim('/');

            var parts = normalized
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => part != "." && part != "..")
                .ToArray();

            return parts.Length == 0 ? fallbackFileName : string.Join("/", parts);
        }

        private static string EnsureUniqueEntryPath(string entryPath, HashSet<string> usedEntryPaths)
        {
            if (usedEntryPaths.Add(entryPath))
                return entryPath;

            string directory = Path.GetDirectoryName(entryPath)?.Replace('\\', '/') ?? string.Empty;
            string fileName = Path.GetFileNameWithoutExtension(entryPath);
            string extension = Path.GetExtension(entryPath);

            for (int index = 2; ; index++)
            {
                string candidateName = $"{fileName}_{index}{extension}";
                string candidate = string.IsNullOrEmpty(directory) ? candidateName : $"{directory}/{candidateName}";
                if (usedEntryPaths.Add(candidate))
                    return candidate;
            }
        }

        internal static void CleanupCollectedFiles(IEnumerable<string> collectedFiles)
        {
            foreach (var filePath in collectedFiles)
            {
                if (IsUnderTempPath(filePath))
                    TryDeleteFile(filePath);
            }
        }

        private static bool IsUnderTempPath(string filePath)
        {
            try
            {
                string tempPath = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string fullPath = Path.GetFullPath(filePath);
                return fullPath.StartsWith(tempPath, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void TryDeleteFile(string filePath)
        {
            try
            {
                if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                    File.Delete(filePath);
            }
            catch
            {
            }
        }
    }
}
