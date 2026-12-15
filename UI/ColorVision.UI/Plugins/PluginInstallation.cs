using Newtonsoft.Json;
using System.IO;
using System.Security.Cryptography;

namespace ColorVision.UI.Plugins;

/// <summary>A manifest is read once per discovery pass. Its logical ID and the actual folder are independent.</summary>
public sealed class PluginInstallation
{
    public string DirectoryPath { get; }
    public string DirectoryName { get; }
    public PluginManifest? Manifest { get; }
    public Exception? ManifestError { get; }
    public string? ManifestId => Manifest?.Id;
    public string? ManifestSha256 { get; }
    public string Id => ManifestId ?? DirectoryName;
    public string? Conflict { get; private set; }

    private PluginInstallation(string directory)
    {
        DirectoryPath = Path.GetFullPath(directory);
        DirectoryName = Path.GetFileName(DirectoryPath);
        string path = Path.Combine(DirectoryPath, "manifest.json");
        try
        {
            Manifest = ReadManifest(path, out string hash);
            ManifestSha256 = hash;
        }
        catch (FileNotFoundException) { } // A legacy installation has no manifest.
        catch (Exception ex) { ManifestError = ex; }
    }

    public static PluginManifest ReadManifest(string path, out string sha256)
    {
        byte[] bytes = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
        var manifest = JsonConvert.DeserializeObject<PluginManifest>(reader.ReadToEnd());
        string? id = manifest?.Id?.Trim();
        if (!IsValidName(id))
            throw new InvalidDataException($"Plugin manifest has a missing or invalid Id: '{path}'.");
        sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        manifest!.Id = id!;
        return manifest;
    }

    public static bool SupportsHost(string? requirement, Version? hostVersion) =>
        string.IsNullOrWhiteSpace(requirement)
        || (hostVersion != null && Version.TryParse(requirement.Trim(), out Version? minimum) && hostVersion >= minimum);

    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name == name.Trim() && !name.EndsWith('.')
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    public static IReadOnlyList<PluginInstallation> Discover(string pluginsDirectory)
    {
        var entries = Directory.EnumerateDirectories(pluginsDirectory)
            .OrderBy(directory => directory, StringComparer.OrdinalIgnoreCase)
            .ThenBy(directory => directory, StringComparer.Ordinal)
            .Select(directory => new PluginInstallation(directory)).ToArray();
        foreach (var group in entries.Where(item => item.ManifestError == null)
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
        {
            string conflict = $"Duplicate plugin Id '{group.Key}': {string.Join(", ", group.Select(item => item.DirectoryPath))}";
            foreach (var entry in group) entry.Conflict = conflict;
        }
        return entries;
    }

    public static string GetEntryPath(string directory, PluginManifest? manifest) =>
        Path.GetFullPath(Path.Combine(directory, GetEntryRelativePath(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)), manifest)));

    public static string GetEntryRelativePath(string directoryName, PluginManifest? manifest)
    {
        string relative = string.IsNullOrWhiteSpace(manifest?.DllName)
            ? directoryName + ".dll" : manifest.DllName;
        if (!relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || Path.IsPathRooted(relative) || relative.Split(['/', '\\']).Any(part => !IsValidName(part)))
            throw new InvalidDataException($"Invalid plugin entry '{relative}' in '{directoryName}'.");
        return relative;
    }
}
