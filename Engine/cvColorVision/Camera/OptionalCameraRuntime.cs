using cvColorVision.Properties;
using log4net;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace cvColorVision;

public sealed class CameraRuntimeRestartRequiredException : InvalidOperationException
{
    internal CameraRuntimeRestartRequiredException(CameraModel model)
        : base(string.Format(CultureInfo.CurrentCulture, Resources.GetString("CameraRuntimeRestartRequired"), model))
    {
    }
}

internal static class OptionalCameraRuntime
{
    private sealed record Package(CameraModel Model, string RelativePath, string FileName, string CachePath, byte[] Hash, long Length)
    {
        public SemaphoreSlim DownloadGate { get; } = new(1, 1);
    }

    private const string LayerLibrary = "SCGDCamLayer.dll";
    private static readonly ILog Log = LogManager.GetLogger(typeof(OptionalCameraRuntime));
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly Lazy<Dictionary<CameraModel, Package>> Packages = new(ReadPackages);
    private static readonly object NativeGate = new();
    private static readonly ConcurrentDictionary<CameraModel, IntPtr> CachedModules = new();
    private static Uri? _downloadRoot;

    internal static void Configure(Uri serviceBaseUri)
    {
        ArgumentNullException.ThrowIfNull(serviceBaseUri);
        if (!serviceBaseUri.IsAbsoluteUri || (serviceBaseUri.Scheme != Uri.UriSchemeHttps && serviceBaseUri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("A camera runtime service must use HTTP or HTTPS.", nameof(serviceBaseUri));
        Volatile.Write(ref _downloadRoot, new Uri(serviceBaseUri, "/download/"));
    }

    internal static Dictionary<CameraModel, InvalidOperationException> PrepareForScan(CameraModel[] models, CancellationToken cancellationToken)
    {
        var failures = new Dictionary<CameraModel, InvalidOperationException>();
        Uri? downloadRoot = Volatile.Read(ref _downloadRoot);
        if (downloadRoot == null || models.Length < 2) return failures;

        string? bundledDirectory = CameraNativeLibrary.BundledRuntimeDirectory;
        var requested = models.ToDictionary(model => model, model => RequiredPackages(model)
            .Where(package => !IsBundled(package, bundledDirectory) && !CachedModules.ContainsKey(package.Model))
            .ToArray());
        var downloads = requested.Values.SelectMany(packages => packages).Distinct()
            .ToDictionary(package => package, package => TryPrepareAsync(package, downloadRoot, cancellationToken));
        Task.WhenAll(downloads.Values).GetAwaiter().GetResult();
        foreach ((CameraModel model, Package[] packages) in requested)
        {
            var failure = packages.Select(package => downloads[package].GetAwaiter().GetResult())
                .FirstOrDefault(error => error != null);
            if (failure != null) failures.Add(model, failure);
        }
        return failures;
    }

    private static async Task<InvalidOperationException?> TryPrepareAsync(Package package, Uri downloadRoot, CancellationToken cancellationToken)
    {
        try
        {
            await EnsureCachedAsync(package, downloadRoot, allowDownload: true, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (InvalidOperationException error) { return error; }
    }

    internal static T Invoke<T>(CameraModel model, Func<T> operation, bool allowDownload = true, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Uri? downloadRoot = Volatile.Read(ref _downloadRoot);
        if (downloadRoot == null) return operation();

        string? bundledDirectory = CameraNativeLibrary.BundledRuntimeDirectory;
        Package[] requested = RequiredPackages(model).Where(package => !IsBundled(package, bundledDirectory)).ToArray();
        foreach (Package package in requested)
        {
            if (!CachedModules.ContainsKey(package.Model))
                EnsureCachedAsync(package, downloadRoot, allowDownload, cancellationToken).GetAwaiter().GetResult();
        }

        lock (NativeGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The shared layer resolves optional SDKs in its module initializer. Loading an SDK
            // afterward cannot repair the layer's cached availability until the layer is reloaded.
            bool layerLoaded = GetModuleHandle(LayerLibrary) != IntPtr.Zero;
            if (!layerLoaded)
                PreloadCachedModules(bundledDirectory, requested);

            if (requested.Any(package => !CachedModules.ContainsKey(package.Model)))
            {
                if (layerLoaded) throw new CameraRuntimeRestartRequiredException(model);
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Resources.GetString("CameraRuntimeLoadFailed"), model));
            }
            return operation();
        }
    }

    private static bool IsBundled(Package package, string? bundledDirectory) =>
        bundledDirectory != null && File.Exists(Path.Combine(bundledDirectory, package.FileName));

    private static IEnumerable<Package> RequiredPackages(CameraModel model)
    {
        // The shipped SCGDCamLayer tests the ToupTek availability flag for IKap as well.
        if (model == CameraModel.IKAP_CARD && Packages.Value.TryGetValue(CameraModel.TOUP_USB, out Package? toup))
            yield return toup;
        if (Packages.Value.TryGetValue(model, out Package? package))
            yield return package;
    }

    private static void PreloadCachedModules(string? bundledDirectory, Package[] requested)
    {
        foreach ((CameraModel model, Package package) in Packages.Value)
        {
            if (CachedModules.ContainsKey(model) || IsBundled(package, bundledDirectory) || !File.Exists(package.CachePath))
                continue;

            try
            {
                using FileStream stream = File.OpenRead(package.CachePath);
                if (IsVerified(stream, package))
                    CachedModules[model] = NativeLibrary.Load(package.CachePath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException or BadImageFormatException)
            {
                if (requested.Contains(package))
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Resources.GetString("CameraRuntimeLoadFailed"), model), error);
                Log.Warn($"Could not preload the cached camera runtime for {model}.", error);
            }
        }
    }

    private static bool IsVerified(FileStream stream, Package package) =>
        stream.Length == package.Length && CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), package.Hash);

    private static async Task EnsureCachedAsync(Package package, Uri downloadRoot, bool allowDownload, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            await package.DownloadGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (HasVerifiedCache(package)) return;
                if (!allowDownload)
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Resources.GetString("CameraRuntimeMissing"), package.Model));

                await DownloadAsync(package, downloadRoot, timeout.Token).ConfigureAwait(false);
            }
            finally { package.DownloadGate.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Log.Warn($"Could not prepare the camera runtime for {package.Model}.", error);
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Resources.GetString("CameraRuntimeDownloadFailed"), package.Model), error);
        }
    }

    private static bool HasVerifiedCache(Package package)
    {
        if (!File.Exists(package.CachePath)) return false;

        using FileStream file = File.OpenRead(package.CachePath);
        return IsVerified(file, package);
    }

    private static async Task DownloadAsync(Package package, Uri downloadRoot, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(package.CachePath)!);
        string temporaryPath = package.CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using HttpResponseMessage response = await Client.GetAsync(new Uri(downloadRoot, package.RelativePath),
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long size && size != package.Length)
                throw new InvalidDataException("The camera runtime download has an unexpected length.");

            using (Stream input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > package.Length)
                        throw new InvalidDataException("The camera runtime download exceeds its expected length.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                }
                if (total != package.Length || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), package.Hash))
                    throw new InvalidDataException("The camera runtime download did not match its bundled metadata.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            try { File.Move(temporaryPath, package.CachePath, overwrite: true); }
            catch (IOException) when (HasVerifiedCache(package))
            {
                // Another ColorVision process published the same verified DLL.
            }
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException error) { Log.Warn("Could not remove an incomplete camera runtime download.", error); }
            catch (UnauthorizedAccessException error) { Log.Warn("Could not remove an incomplete camera runtime download.", error); }
        }
    }

    private static Dictionary<CameraModel, Package> ReadPackages()
    {
        using Stream stream = typeof(OptionalCameraRuntime).Assembly.GetManifestResourceStream("cvColorVision.OptionalCameraRuntimes")
            ?? throw new InvalidDataException("Optional camera runtime metadata is missing.");
        using JsonDocument document = JsonDocument.Parse(stream);
        var packages = new Dictionary<CameraModel, Package>();
        foreach (JsonElement item in document.RootElement.GetProperty("packages").EnumerateArray())
        {
            string modelName = item.GetProperty("model").GetString() ?? "";
            string relativePath = item.GetProperty("relativePath").GetString() ?? "";
            byte[] hash = Convert.FromHexString(item.GetProperty("sha256").GetString() ?? "");
            long length = item.GetProperty("length").GetInt64();
            string fileName = relativePath[(relativePath.LastIndexOf('/') + 1)..];
            string hashDirectory = Convert.ToHexStringLower(hash);
            if (!Enum.TryParse(modelName, out CameraModel model) || modelName != model.ToString() || !Enum.IsDefined(model)
                || hash.Length != 32 || length <= 0 || !fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || relativePath != $"Tool/CameraRuntime/{modelName}/{hashDirectory}/{fileName}")
                throw new InvalidDataException($"Invalid optional camera runtime metadata for {modelName}.");

            string cachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ColorVision", "CameraRuntime", modelName, hashDirectory, fileName);
            packages.Add(model, new Package(model, relativePath, fileName, cachePath, hash, length));
        }
        return packages;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandle(string moduleName);
}
