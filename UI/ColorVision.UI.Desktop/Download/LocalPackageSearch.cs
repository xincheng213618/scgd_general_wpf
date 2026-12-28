using ColorVision.UI.Search;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;

namespace ColorVision.UI.Desktop.Download;

/// <summary>Finds existing paths without opening installers or inspecting archive contents.</summary>
public sealed class LocalPackageSearch(SearchConfig config)
{
    public bool CanSearchEverything => config.EnableEverythingSearch && EverythingIndex.IsAvailable(config.EverythingPath);

    // Stopping after a cache hit avoids starting Everything. Include legacy per-download folders.
    public async IAsyncEnumerable<string> FindAsync(string cacheDirectory, string filePattern,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePattern);
        if (filePattern.IndexOfAny(['\\', '/', ':', '"', '\0']) >= 0)
            throw new ArgumentException("Expected a file name or wildcard pattern.", nameof(filePattern));

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var path in await Task.Run(() => ReadCache(cacheDirectory, filePattern, cancellationToken), cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seen.Add(path)) yield return path;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!config.EnableEverythingSearch) yield break;
        var matches = await EverythingIndex.QueryAsync(config.EverythingPath, filePattern, cancellationToken).ConfigureAwait(false);
        foreach (string path in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seen.Add(path) && FileSystemName.MatchesSimpleExpression(filePattern, Path.GetFileName(path))
                && IsLocalDrive(path) && IsCandidate(path))
                yield return path;
        }
    }

    private static List<string> ReadCache(string directory, string pattern, CancellationToken token)
    {
        List<string> paths = [];
        if (!Directory.Exists(directory)) return paths;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (string path in Directory.EnumerateFiles(Path.GetFullPath(directory), pattern, options))
            {
                token.ThrowIfCancellationRequested();
                if (IsCandidate(path)) paths.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return paths;
    }

    internal static bool IsLocalDrive(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
        && !path.AsSpan(2).Contains(':') && new DriveInfo(path[..3]).DriveType is DriveType.Fixed or DriveType.Removable;

    private static bool IsCandidate(string path)
    {
        try
        {
            FileInfo file = new(path);
            return file.Exists
                && (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0
                && !File.Exists(path + ".aria2") && !File.Exists(path + ".partial");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}
