using ColorVision.UI.Plugins;
using Newtonsoft.Json;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ColorVision.UI.Desktop.Marketplace
{
    internal sealed class MarketplacePackagePreflight
    {
        public bool IsValid { get; init; }
        public PluginManifest? Manifest { get; init; }

        public string ErrorMessage { get; init; } = string.Empty;
    }

    internal static class MarketplacePackagePreflightReader
    {
        private const long MaximumManifestBytes = 1_048_576;

        public static MarketplacePackagePreflight Read(string packagePath, MarketplacePackageRequest? request = null, bool checkVersion = true)
        {
            try
            {
                using ZipArchive archive = ZipFile.OpenRead(packagePath);
                List<ZipArchiveEntry> allManifestEntries = archive.Entries
                    .Where(entry => string.Equals(Path.GetFileName(entry.FullName), "manifest.json", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (allManifestEntries.Any(entry => !IsSafeArchivePath(entry.FullName)))
                    return Invalid("The package contains an unsafe manifest path.");

                List<ZipArchiveEntry> manifestEntries = allManifestEntries
                    .Where(entry => GetPathSegments(entry.FullName).Length <= 2)
                    .ToList();
                if (manifestEntries.Count == 0)
                    return Valid();
                if (manifestEntries.Count > 1)
                    return Invalid("The package contains more than one top-level manifest.json.");

                ZipArchiveEntry manifestEntry = manifestEntries[0];
                if (manifestEntry.Length > MaximumManifestBytes)
                    return Invalid($"manifest.json exceeds the {MaximumManifestBytes:N0}-byte inspection limit.");

                PluginManifest manifest = ReadManifest(manifestEntry);
                manifest.Id = manifest.Id?.Trim() ?? string.Empty;
                if (!PluginInstallation.IsValidName(manifest.Id))
                    return Invalid("Manifest id is missing or invalid.");
                if (request != null
                    && !string.Equals(manifest.Id, request.PluginId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return Invalid($"Manifest id '{manifest.Id}' does not match requested package '{request.PluginId.Trim()}'.");
                }

                // Older overlay packages may omit a version. A declared version must identify the selected release.
                if (checkVersion && request != null && !string.IsNullOrWhiteSpace(manifest.Version)
                    && !SameRelease(manifest.Version.Trim(), request.Version.Trim()))
                {
                    return Invalid($"Manifest version '{manifest.Version.Trim()}' does not match requested version '{request.Version.Trim()}'.");
                }

                if (!string.IsNullOrWhiteSpace(manifest.DllName))
                {
                    string relative = PluginInstallation.GetEntryRelativePath(manifest.Id, manifest).Replace('\\', '/');
                    string path = manifestEntry.FullName.Replace('\\', '/');
                    string entryPath = path[..(path.LastIndexOf('/') + 1)] + relative;
                    if (!archive.Entries.Any(entry => entry.Length > 0
                        && string.Equals(entry.FullName.Replace('\\', '/'), entryPath, StringComparison.OrdinalIgnoreCase)))
                        return Invalid($"The package has a missing or empty plugin entry '{relative}'.");
                }

                return Valid(manifest);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                return Invalid(ex.Message);
            }
        }

        private static bool SameRelease(string declared, string requested)
        {
            if (string.Equals(declared, requested, StringComparison.OrdinalIgnoreCase))
                return true;

            return Version.TryParse(declared, out Version? left) && Version.TryParse(requested, out Version? right)
                && left.Major == right.Major && left.Minor == right.Minor
                && Math.Max(0, left.Build) == Math.Max(0, right.Build)
                && Math.Max(0, left.Revision) == Math.Max(0, right.Revision);
        }

        private static PluginManifest ReadManifest(ZipArchiveEntry entry)
        {
            using Stream stream = entry.Open();
            using var reader = new StreamReader(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
            var jsonBuilder = new StringBuilder((int)Math.Min(entry.Length, MaximumManifestBytes));
            char[] buffer = new char[8_192];
            int charactersRead;
            while ((charactersRead = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (jsonBuilder.Length + charactersRead > MaximumManifestBytes)
                    throw new InvalidDataException($"manifest.json exceeds the {MaximumManifestBytes:N0}-character inspection limit.");
                jsonBuilder.Append(buffer, 0, charactersRead);
            }

            string json = jsonBuilder.ToString();
            return JsonConvert.DeserializeObject<PluginManifest>(json, new JsonSerializerSettings { MaxDepth = 64 })
                ?? throw new JsonException("manifest.json must contain a JSON object.");
        }

        private static bool IsSafeArchivePath(string path)
        {
            string[] segments = GetPathSegments(path);
            return segments.Length > 0
                && !Path.IsPathRooted(path)
                && !path.Contains(':')
                && segments.All(segment => segment is not "." and not "..");
        }

        private static string[] GetPathSegments(string path)
        {
            return path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        }

        private static MarketplacePackagePreflight Valid(PluginManifest? manifest = null)
        {
            return new MarketplacePackagePreflight { IsValid = true, Manifest = manifest };
        }

        private static MarketplacePackagePreflight Invalid(string message)
        {
            return new MarketplacePackagePreflight
            {
                ErrorMessage = string.IsNullOrWhiteSpace(message) ? "Unknown package inspection error." : message.Trim(),
            };
        }
    }
}
