using ColorVision.UI.Marketplace;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.Update;

/// <summary>Maintains a separate, persistent update identity for each configured HTTP origin.</summary>
public static class UpdateHistoryDeviceIdentity
{
    private const int KeyLength = 32;
    private static readonly ConcurrentDictionary<string, DeviceIdentity> Identities = new(StringComparer.Ordinal);
    private static readonly object SeedGate = new();
    private static byte[]? _seed;

    internal static Uri OfficialFeedbackEndpoint { get; } = new(MarketplaceConfig.BuildApiUrl("api/feedback"));

    private sealed record DeviceIdentity(string Key, string Id);

    internal static string StorageDirectory
    {
        get
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(profile))
                throw new IOException("The current profile has no local application data directory.");
            return Path.Combine(profile, "ColorVision", "UpdateHistory");
        }
    }

    /// <summary>Returns the public identifier for a configured update request using only cached state.</summary>
    public static string? TryGetDeviceId(Uri requestUri) => TryGetCachedIdentity(requestUri)?.Id;

    /// <summary>Prepares an identity on a worker thread. Update requests can proceed if local storage is unavailable.</summary>
    public static Task PrepareAsync(Uri requestUri) => PrepareOriginAsync(FindConfiguredOrigin(requestUri));

    internal static bool IsOfficialFeedbackEndpoint(Uri endpoint) => IsHttpRequest(endpoint)
        && string.Equals(endpoint.AbsoluteUri, OfficialFeedbackEndpoint.AbsoluteUri, StringComparison.Ordinal);

    /// <summary>Returns only the public update identifier for the fixed official feedback endpoint.</summary>
    internal static async Task<string?> TryGetOfficialFeedbackDeviceIdAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        if (!IsOfficialFeedbackEndpoint(endpoint))
            return null;

        string origin = OfficialFeedbackEndpoint.GetLeftPart(UriPartial.Authority);
        await PrepareOriginAsync(origin).WaitAsync(cancellationToken).ConfigureAwait(false);
        return Identities.TryGetValue(origin, out DeviceIdentity? identity) ? identity.Id : null;
    }

    private static Task PrepareOriginAsync(string? origin)
    {
        if (origin == null || Identities.ContainsKey(origin))
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            try
            {
                Identities.GetOrAdd(origin, static value =>
                {
                    byte[] seed;
                    lock (SeedGate)
                        seed = _seed ??= LoadDeviceSeed();
                    string key = DeriveKey(seed, value);
                    return new DeviceIdentity(key, Hash(key));
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // Identity is optional for existing update requests; the history worker retries.
            }
        });
    }

    /// <summary>Returns a write key exclusively for the configured history endpoint.</summary>
    internal static async Task<string?> GetHistoryDeviceKeyAsync(Uri endpoint)
    {
        if (!IsConfiguredHistoryEndpoint(endpoint))
            return null;

        await PrepareAsync(endpoint).ConfigureAwait(false);
        return TryGetCachedIdentity(endpoint)?.Key;
    }

    internal static bool IsConfiguredHistoryEndpoint(Uri endpoint) => MarketplaceConfig.ServiceBaseUrls.Any(source =>
        TryGetHistoryEndpoint(source) is Uri configured && configured.Equals(endpoint));

    public static Uri? TryGetConfiguredHistoryEndpoint(string? source)
    {
        Uri? endpoint = source == null ? null : TryGetHistoryEndpoint(source);
        return endpoint != null && IsConfiguredHistoryEndpoint(endpoint) ? endpoint : null;
    }

    private static Uri? TryGetHistoryEndpoint(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) || !IsHttpRequest(uri))
            return null;

        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/api/app/update-history");
    }

    internal static Uri? TryGetHistoryEndpointForRequest(Uri requestUri)
    {
        string? source = FindConfiguredSource(requestUri);
        return source == null ? null : TryGetHistoryEndpoint(source);
    }

    private static DeviceIdentity? TryGetCachedIdentity(Uri requestUri)
    {
        string? origin = FindConfiguredOrigin(requestUri);
        return origin != null && Identities.TryGetValue(origin, out DeviceIdentity? identity) ? identity : null;
    }

    private static string? FindConfiguredOrigin(Uri requestUri) =>
        FindConfiguredSource(requestUri) == null ? null : requestUri.GetLeftPart(UriPartial.Authority);

    private static string? FindConfiguredSource(Uri requestUri)
    {
        if (!IsHttpRequest(requestUri, allowQuery: true))
            return null;

        string origin = requestUri.GetLeftPart(UriPartial.Authority);
        string? bestMatch = null;
        int longestPath = -1;
        foreach (string configured in MarketplaceConfig.ServiceBaseUrls)
        {
            if (!Uri.TryCreate(configured, UriKind.Absolute, out Uri? source)
                || !IsHttpRequest(source)
                || !string.Equals(source.GetLeftPart(UriPartial.Authority), origin, StringComparison.OrdinalIgnoreCase))
                continue;

            string basePath = source.AbsolutePath.TrimEnd('/');
            if (basePath.Length > longestPath && (requestUri.AbsolutePath.Equals(basePath, StringComparison.Ordinal)
                || requestUri.AbsolutePath.StartsWith(basePath + "/", StringComparison.Ordinal)))
            {
                bestMatch = configured;
                longestPath = basePath.Length;
            }
        }
        return bestMatch;
    }

    private static bool IsHttpRequest(Uri uri, bool allowQuery = false) => uri.IsAbsoluteUri
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
        && (allowQuery || uri.Query.Length == 0);

    private static byte[] LoadDeviceSeed()
    {
        string localDirectory = Path.Combine(StorageDirectory, "Identity");
        try
        {
            if (ReadSeed(Path.Combine(localDirectory, "device-seed.dat"), DataProtectionScope.CurrentUser) is { } existingFallback)
                return existingFallback;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // A shared seed may still be available.
        }

        string commonProfile = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (Path.IsPathFullyQualified(commonProfile))
        {
            try
            {
                return LoadOrCreateSeed(Path.Combine(commonProfile, "ColorVision", "UpdateHistoryIdentity"),
                    DataProtectionScope.LocalMachine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // Locked-down installations can still maintain a persistent identity for this Windows profile.
            }
        }
        return LoadOrCreateSeed(localDirectory, DataProtectionScope.CurrentUser);
    }

    internal static byte[] LoadOrCreateSeed(string directory, DataProtectionScope scope)
    {
        string path = Path.Combine(directory, "device-seed.dat");
        if (ReadSeed(path, scope) is { } existing)
            return existing;

        Directory.CreateDirectory(directory);
        byte[] candidate = RandomNumberGenerator.GetBytes(KeyLength);
        string temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream stream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(ProtectedData.Protect(candidate, optionalEntropy: null, scope));
                stream.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temporaryPath, path);
                return candidate;
            }
            catch (IOException) when (File.Exists(path))
            {
                // A different ColorVision process won the atomic publish.
                return ReadSeed(path, scope) ?? throw new IOException("The update device seed disappeared.");
            }
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static byte[]? ReadSeed(string path, DataProtectionScope scope)
    {
        try
        {
            byte[] seed = ProtectedData.Unprotect(File.ReadAllBytes(path), optionalEntropy: null, scope);
            return seed.Length == KeyLength ? seed : throw new IOException("The update device seed has an invalid length.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static string DeriveKey(byte[] seed, string origin) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(seed, Encoding.UTF8.GetBytes("ColorVision update history v1\0" + origin)));

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
