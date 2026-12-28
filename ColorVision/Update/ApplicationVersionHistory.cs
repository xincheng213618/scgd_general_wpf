using ColorVision.UI.Desktop.Download;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Update;

internal sealed record DownloadedApplicationVersion(int? Id, string FilePath, Version Version, long Size, DateTime CreatedAt,
    string? ContentSha256, string? ExpectedSha256)
{
    public string FileName => Path.GetFileName(FilePath);
    public bool IsIncremental => Path.GetExtension(FilePath).Equals(".cvx", StringComparison.OrdinalIgnoreCase);
    public string PackageType => DisplayText.Get(Id == null ? "本地安装包" : IsIncremental ? "增量包" : "完整安装包");
    public string SizeText => $"{Size / 1048576d:N2} MB";
}

internal static class ApplicationVersionHistory
{
    internal static bool CanRestore(Version current, Version candidate, bool incremental) =>
        candidate.Major == current.Major && candidate.Minor == current.Minor && candidate.Build == current.Build
        // The .1 incremental is a bridge from the previous checkpoint, not a reverse delta.
        && candidate.Revision >= (incremental ? 2 : 1) && candidate < current;

    internal static async Task<IReadOnlyList<DownloadedApplicationVersion>> FindAsync(Version current,
        IReadOnlyList<DownloadEntry> entries, LocalPackageSearch? search, CancellationToken cancellationToken)
    {
        Dictionary<Version, DownloadedApplicationVersion> results = [];
        foreach (DownloadEntry entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Inspect(current, entry) is not { } package) continue;
            // Prefer a full installer when both formats were downloaded for the same version.
            if (!results.TryGetValue(package.Version, out var previous) || (previous.IsIncremental && !package.IsIncremental))
                results[package.Version] = package;
        }
        if (search is { CanSearchEverything: true })
        {
            // An indexed file must never bypass its download record or displace an existing version.
            var recorded = entries.Select(entry => entry.SavePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string pattern = $"ColorVision-{current.Major}.{current.Minor}.{current.Build}.*.exe";
            await foreach (string path in search.FindAsync(AutoUpdater.GetApplicationPackageCacheDirectory(false), pattern, cancellationToken))
            {
                if (recorded.Contains(path) || ParseVersion(current, path, false) is not { } version || results.ContainsKey(version)) continue;
                if (LocalFile(path, version) is { } package) results.Add(version, package);
            }
        }
        return results.Values.OrderByDescending(item => item.Version).ToArray();
    }

    private static DownloadedApplicationVersion? LocalFile(string path, Version version)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return new(null, path, version, file.Length, file.LastWriteTime, null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static Version? ParseVersion(Version current, string path, bool incremental)
    {
        string name = Path.GetFileName(path);
        string prefix = incremental ? "ColorVision-Update-[" : "ColorVision-";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length <= prefix.Length) return null;
        ReadOnlySpan<char> number = stem.AsSpan(prefix.Length);
        int suffix = number.IndexOfAny("] (_");
        if (suffix >= 0) number = number[..suffix];
        if (!Version.TryParse(number, out Version? version) || !CanRestore(current, version, incremental)) return null;

        string canonicalName = incremental ? AutoUpdater.GetIncrementalPackageFileName(version) : AutoUpdater.GetReleasePackageFileName(version);
        return AutoUpdater.IsApplicationPackageName(name, canonicalName) ? version : null;
    }

    private static DownloadedApplicationVersion? Inspect(Version current, DownloadEntry entry)
    {
        string path = entry.SavePath;
        if (entry.Status != (int)DownloadStatus.Completed || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        bool incremental = path.EndsWith(".cvx", StringComparison.OrdinalIgnoreCase);
        if (ParseVersion(current, path, incremental) is not { } version) return null;
        try
        {
            FileInfo file = new(path);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length <= 0
                || (entry.TotalBytes > 0 && file.Length != entry.TotalBytes)
                || (entry.DownloadedBytes > 0 && file.Length != entry.DownloadedBytes)
                || !AutoUpdater.IsApplicationPackageFileReady(path, incremental, version))
                return null;

            return new(entry.Id, path, version, file.Length, entry.CreateTime, entry.ContentSha256, entry.ExpectedSha256);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // Keep the selected file open through staging. A deleted record, replaced file or interrupted
    // download stops the restore without looking up a different package or contacting a server.
    internal static async Task<bool> RestoreAsync(DownloadedApplicationVersion selected, Version current,
        Func<IReadOnlyList<DownloadEntry>> readEntries, Func<DownloadedApplicationVersion, bool> install, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(selected.FilePath)) throw PackageChanged();
        using FileStream package = new(selected.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        if (selected.Id is int id)
        {
            DownloadEntry? entry = readEntries().FirstOrDefault(item => item.Id == id);
            if (entry == null || !string.Equals(entry.SavePath, selected.FilePath, StringComparison.OrdinalIgnoreCase)
                || Inspect(current, entry) != selected)
                throw PackageChanged();
        }
        else if (ParseVersion(current, selected.FilePath, false) != selected.Version
            || LocalFile(selected.FilePath, selected.Version) != selected || File.Exists(selected.FilePath + ".partial")
            || Aria2cDownloadManager.IsPathProtectedFromCleanup(selected.FilePath)
            || !AutoUpdater.IsApplicationPackageFileReady(selected.FilePath, false, selected.Version))
            throw PackageChanged();
        if (!string.IsNullOrWhiteSpace(selected.ContentSha256) || !string.IsNullOrWhiteSpace(selected.ExpectedSha256))
        {
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(package, cancellationToken).ConfigureAwait(false));
            if ((!string.IsNullOrWhiteSpace(selected.ContentSha256) && !hash.Equals(selected.ContentSha256, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(selected.ExpectedSha256) && !hash.Equals(selected.ExpectedSha256, StringComparison.OrdinalIgnoreCase)))
                throw PackageChanged();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return install(selected);
    }

    private static InvalidDataException PackageChanged() =>
        new(DisplayText.Get("所选安装包已被移除或校验失败，请刷新后重新选择。"));
}
