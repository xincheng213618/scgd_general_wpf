using log4net;
using Newtonsoft.Json;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ProjectKB;

internal sealed class KBConfigurationFile(string path)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(KBConfigurationFile));
    private readonly string fullPath = Path.GetFullPath(path);
    private byte[]? loadedBytes;
    private bool loaded;

    internal T? Load<T>() where T : class
    {
        byte[]? bytes = ReadIfPresent();
        T? value = null;
        if (bytes != null)
        {
            try
            {
                using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true));
                value = JsonConvert.DeserializeObject<T>(reader.ReadToEnd());
            }
            catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
            {
                throw new InvalidDataException($"配置文件格式错误：{fullPath}", ex);
            }
            if (value == null) throw new InvalidDataException($"配置文件没有有效内容：{fullPath}");
        }

        loadedBytes = bytes;
        loaded = true;
        return value;
    }

    internal void Save<T>(T value) where T : class
    {
        if (!loaded) throw new InvalidOperationException($"配置文件尚未成功读取：{fullPath}");

        byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value, Formatting.Indented));
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())));
        using var mutex = new Mutex(false, $"Local\\ColorVision.ProjectKB.Config.{key}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException($"等待配置文件写入锁超时：{fullPath}");
        }
        catch (AbandonedMutexException) { /* The lock is now owned. Recheck the file before writing. */ }

        try
        {
            byte[]? currentBytes = ReadIfPresent();
            if (!SameBytes(currentBytes, loadedBytes)) throw new IOException($"配置文件已被其他操作修改：{fullPath}");
            if (SameBytes(currentBytes, bytes)) return;

            string directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            string temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            bool ownsTemporaryFile = false;
            try
            {
                using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemporaryFile = true;
                    output.Write(bytes);
                    output.Flush(flushToDisk: true);
                }

                if (currentBytes == null) File.Move(temporaryPath, fullPath);
                else File.Replace(temporaryPath, fullPath, destinationBackupFileName: null);
                loadedBytes = bytes;
            }
            finally
            {
                try { if (ownsTemporaryFile) File.Delete(temporaryPath); }
                catch (Exception ex) when (IsFileError(ex)) { log.Warn($"清理配置临时文件失败：{temporaryPath}", ex); }
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private byte[]? ReadIfPresent()
    {
        try { return File.ReadAllBytes(fullPath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static bool SameBytes(byte[]? left, byte[]? right) =>
        left == null ? right == null : right != null && left.AsSpan().SequenceEqual(right);

    internal static bool IsFileError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or DecoderFallbackException or TimeoutException;
}
