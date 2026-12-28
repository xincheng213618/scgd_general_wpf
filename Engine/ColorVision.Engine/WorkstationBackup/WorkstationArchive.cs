using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace ColorVision.Engine.Backup;

internal sealed record BackupPart(string Id, int Schema, string EntryName, string ProducerVersion, string Summary, long Size, string Sha256);

internal sealed record BackupManifest(string Format, int Version, Guid BackupId, DateTimeOffset Created,
    string ApplicationVersion, string DatabaseScope, BackupPart[] Parts);

/// <summary>Holds the same file open from preview through verification and staging.</summary>
internal sealed class WorkstationArchive : IDisposable
{
    internal const string Extension = ".xbak";
    private const string Format = "ColorVision.WorkstationBackup";
    private const string ManifestEntry = "backup.json";
    private const int MaxParts = 128;
    private const int MaxManifestBytes = 1024 * 1024;
    internal const long MaxSettingsBytes = 64L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        WriteIndented = true
    };
    private readonly FileStream source;
    private readonly ZipArchive? archive;
    internal BackupManifest Manifest { get; }
    internal bool IsLegacy => archive == null;

    internal static bool IsBackupFile(string path) =>
        Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".sql", StringComparison.OrdinalIgnoreCase);

    internal WorkstationArchive(string path) : this(path, pending: false) { }

    private WorkstationArchive(string path, bool pending)
    {
        if (!pending && !IsBackupFile(path)) throw new InvalidDataException("请选择 .xbak 或 .sql 备份。");
        source = File.Open(path, FileMode.Open, FileAccess.Read, pending ? FileShare.None : FileShare.Read);
        try
        {
            if (source.Length == 0) throw new InvalidDataException("备份文件为空。");
            if (!pending && Path.GetExtension(path).Equals(".sql", StringComparison.OrdinalIgnoreCase))
            {
                Manifest = new BackupManifest("SQL", 1, Guid.Empty, File.GetLastWriteTimeUtc(path), "", "legacy",
                    [new BackupPart(MySqlBackupProvider.Key, 1, "", "", EngineLocalization.Get("旧版 SQL，执行范围取决于脚本内容"), source.Length, "")]);
                return;
            }

            archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            var manifest = archive.GetEntry(ManifestEntry);
            if (manifest == null || manifest.Length is <= 0 or > MaxManifestBytes || archive.Entries.Count > MaxParts + 1)
                throw new InvalidDataException("工位备份清单缺失或超出范围。");
            using var metadata = new MemoryStream();
            using (var input = manifest.Open())
                CopyExactly(input, metadata, manifest.Length);
            Manifest = JsonSerializer.Deserialize<BackupManifest>(metadata.ToArray(), Json)
                ?? throw new InvalidDataException("工位备份清单为空。");
            if (Manifest.Format != Format || Manifest.Version != 1 || Manifest.BackupId == Guid.Empty ||
                Manifest.Created == default || !ValidText(Manifest.ApplicationVersion, 100) || Manifest.Parts.Length is 0 or > MaxParts)
                throw new InvalidDataException("无法识别工位备份格式或版本。");

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestEntry };
            foreach (BackupPart part in Manifest.Parts)
            {
                if (part == null || !ValidId(part.Id) || part.Schema < 1 || part.Sha256.Length != 64 ||
                    !part.Sha256.All(char.IsAsciiHexDigit) || !ValidText(part.Summary, 1024) || !ValidText(part.ProducerVersion, 100) ||
                    part.EntryName != EntryFor(part.Id) ||
                    !allowed.Add(part.EntryName) || archive.GetEntry(part.EntryName)?.Length != part.Size)
                    throw new InvalidDataException("备份项目缺失、重复或清单与内容不符。");
                CheckSize(part.Id, part.Size);
            }
            bool hasSql = Manifest.Parts.Any(p => p.Id == MySqlBackupProvider.Key);
            if (hasSql ? Manifest.DatabaseScope is not ("full" or "migration") : Manifest.DatabaseScope != "none")
                throw new InvalidDataException("SQL 备份范围与清单不一致。");
            if (archive.Entries.Count != allowed.Count || archive.Entries.Any(e => !allowed.Remove(e.FullName)))
                throw new InvalidDataException("备份包含有重复或未登记的文件。");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static bool ValidId(string id) => id.Length is > 0 and <= 80 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool ValidText(string text, int limit) => text.Length <= limit && !text.Any(char.IsControl);
    private static string EntryFor(string id) => id == MySqlBackupProvider.Key ? "mysql/database.sql" : $"settings/{id}.json";

    private static void CheckSize(string id, long size)
    {
        if (size <= 0 || (id != MySqlBackupProvider.Key && size > MaxSettingsBytes))
            throw new InvalidDataException($"备份项目 {id} 内容为空或超出大小限制。");
    }

    internal static void Create(string path, string applicationVersion,
        IReadOnlyList<(IWorkstationBackupProvider Provider, FileStream Input, string Summary)> items)
    {
        if (items.Count is 0 or > MaxParts || items.Any(i => !ValidId(i.Provider.Id)) ||
            items.Select(i => i.Provider.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            throw new InvalidDataException("备份模块无效或重复。");

        WriteNewFile(path, output =>
        {
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            var parts = new List<BackupPart>();
            foreach (var (provider, input, summary) in items)
            {
                CheckSize(provider.Id, input.Length);
                if (provider.SchemaVersion < 1 || !ValidText(summary, 1024))
                    throw new InvalidDataException($"备份项目 {provider.Id} 版本或摘要无效。");
                string version = provider.GetType().Assembly.GetName().Version?.ToString() ?? "";
                var part = new BackupPart(provider.Id, provider.SchemaVersion, EntryFor(provider.Id), version, summary, input.Length, "");
                using var entry = zip.CreateEntry(part.EntryName, CompressionLevel.Fastest).Open();
                string digest = CopyExactly(input, entry, input.Length);
                parts.Add(part with { Sha256 = digest });
            }
            string scope = parts.Any(p => p.Id == MySqlBackupProvider.Key) ? "migration" : "none";
            var manifest = new BackupManifest(Format, 1, Guid.NewGuid(), DateTimeOffset.UtcNow, applicationVersion, scope, parts.ToArray());
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
            if (bytes.Length > MaxManifestBytes) throw new InvalidDataException("备份清单过大。");
            using var metadata = zip.CreateEntry(ManifestEntry).Open();
            metadata.Write(bytes);
        });
    }

    internal static void VerifyPending(string path)
    {
        using var backup = new WorkstationArchive(path, pending: true);
        foreach (var part in backup.Manifest.Parts) backup.CopyPart(part, Stream.Null);
    }

    internal void Extract(BackupPart part, string destination)
    {
        if (!Manifest.Parts.Contains(part)) throw new InvalidDataException("未找到该备份项目。");
        var volume = Path.GetPathRoot(Path.GetFullPath(destination));
        if (volume is { Length: 3 } && new DriveInfo(volume) is { DriveType: DriveType.Fixed } drive && drive.AvailableFreeSpace < part.Size)
            throw new IOException($"磁盘 {volume} 空间不足，无法展开 {part.Id}。");
        WriteNewFile(destination, output => CopyPart(part, output));
    }

    private void CopyPart(BackupPart part, Stream output)
    {
        if (archive == null)
        {
            source.Position = 0;
            CopyExactly(source, output, part.Size);
            return;
        }
        using var entry = archive.GetEntry(part.EntryName)!.Open();
        string digest = CopyExactly(entry, output, part.Size);
        if (!string.Equals(digest, part.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"备份项目 {part.Id} 校验失败。");
    }

    private static string CopyExactly(Stream input, Stream output, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        while (length > 0)
        {
            int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
            if (read == 0) throw new InvalidDataException("备份数据不完整。");
            hash.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
            length -= read;
        }
        if (input.ReadByte() != -1) throw new InvalidDataException("备份数据超过清单中的大小。");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void WriteNewFile(string destination, Action<Stream> write)
    {
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(output);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, destination);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public void Dispose()
    {
        archive?.Dispose();
        source.Dispose();
    }
}
