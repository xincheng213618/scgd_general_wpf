using System;
using System.IO;
using System.Security.Cryptography;

namespace ColorVision.Engine.Services.Devices.Spectrum.Tools;

internal sealed class SpectrumDriverToolPackage(string cacheDirectory)
{
    internal const string FileName = "zadig-2.4.exe";
    internal const string ReleasePage = "https://github.com/pbatard/libwdi/releases/tag/b721";
    internal const string DownloadUrl = "https://github.com/pbatard/libwdi/releases/download/b721/" + FileName;
    internal const string Sha256 = "4B7C58696B7A809525F6ABCEA9B3E9C1BF91518EBDC0D19AF31E219654074342";
    internal const int FileSize = 5_158_456;

    internal string CacheDirectory { get; } = Path.Combine(Path.GetFullPath(cacheDirectory), "SpectrumDriver");

    internal string? FindCachedPath()
    {
        if (!Directory.Exists(CacheDirectory)) return null;

        // The download manager adds a numbered suffix when the original name is occupied.
        foreach (string path in Directory.EnumerateFiles(CacheDirectory, "zadig-2.4*.exe"))
        {
            using FileStream? file = OpenVerified(path);
            if (file != null) return path;
        }

        return null;
    }

    internal bool OwnsPath(string path) =>
        string.Equals(Path.GetDirectoryName(path), CacheDirectory, StringComparison.OrdinalIgnoreCase);

    internal FileStream? OpenVerified(string path)
    {
        if (!OwnsPath(path)) return null;

        FileStream? file = null;
        try
        {
            file = File.OpenRead(path);
            if (file.Length != FileSize || Convert.ToHexString(SHA256.HashData(file)) != Sha256) return null;

            FileStream verified = file;
            file = null;
            return verified;
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        finally
        {
            file?.Dispose();
        }
    }
}
