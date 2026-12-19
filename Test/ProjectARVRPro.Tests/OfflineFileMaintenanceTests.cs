using Microsoft.Data.Sqlite;
using ProjectARVRPro.Offline;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace ProjectARVRPro.Tests;

public sealed class OfflineFileMaintenanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ColorVisionOfflineMaintenanceTests-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(7)]
    [InlineData(0)]
    public void OnlyExpiredGuidCopiesAreScannedAndLiveSessionsRemainProtected(int retentionDays)
    {
        string old = CreateCopy(Guid.NewGuid().ToString("N"));
        string active = CreateCopy(Guid.NewGuid().ToString("N"), active: true);
        string unknown = CreateCopy("external-feedback");
        string original = Path.Combine(_root, "original.zip");
        File.WriteAllText(original, "original data");
        var category = Assert.Single(new OfflineFileMaintenanceProvider(_root).GetCategories());
        Assert.Equal(_root, Assert.Single(category.SourceDirectories));
        if (retentionDays == 0)
        {
            Directory.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-1));
            File.SetLastWriteTimeUtc(Path.Combine(old, "ProjectARVRPro.db"), DateTime.UtcNow.AddDays(-1));
        }

        var scan = category.Scan(retentionDays, null, CancellationToken.None);
        Assert.False(category.DefaultSelected);
        Assert.Equal(Path.Combine(old, "ProjectARVRPro.db"), Assert.Single(scan.Files).FullPath);
        Assert.Equal(1, category.Scan(retentionDays, scan, CancellationToken.None).ReusedFileCount);
        var result = category.Cleanup(scan, CancellationToken.None);

        Assert.Equal(1, result.DeletedCount);
        Assert.True(File.Exists(Path.Combine(active, "ProjectARVRPro.db")));
        Assert.True(File.Exists(Path.Combine(unknown, "ProjectARVRPro.db")));
        Assert.True(File.Exists(original));
    }

    [Fact]
    public async Task ReleaseRetriesAClosingReaderWithoutDroppingTheOwnerMarkerEarly()
    {
        string directory = CreateCopy(Guid.NewGuid().ToString("N"), active: true);
        string database = Path.Combine(directory, "ProjectARVRPro.db");
        Task releasing;
        using (File.Open(database, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            releasing = OfflineFileMaintenanceProvider.ReleaseImportAsync(directory);
            Assert.False(releasing.IsCompleted);
            Assert.True(OfflineFileMaintenanceProvider.IsProtected(directory, 0));
            Assert.True(File.Exists(directory + ".owner.json"));
        }
        await releasing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(Directory.Exists(directory));
        Assert.False(File.Exists(directory + ".owner.json"));
    }

    [Fact]
    public async Task ReleaseRefusesForeignCopiesAndKeepsUnexpectedFiles()
    {
        string foreign = CreateCopy(Guid.NewGuid().ToString("N"));
        string own = CreateCopy(Guid.NewGuid().ToString("N"), active: true);
        File.WriteAllText(Path.Combine(own, "other.txt"), "keep");
        await OfflineFileMaintenanceProvider.ReleaseImportAsync(foreign);
        await OfflineFileMaintenanceProvider.ReleaseImportAsync(own);
        Assert.True(File.Exists(Path.Combine(foreign, "ProjectARVRPro.db")));
        Assert.True(File.Exists(foreign + ".owner.json"));
        Assert.False(File.Exists(Path.Combine(own, "ProjectARVRPro.db")));
        Assert.False(File.Exists(own + ".owner.json"));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(own, "other.txt")));
    }

    [Fact]
    public void ManualCleanupRemovesConfirmedIdleCopiesAndOldEmptyFoldersOnly()
    {
        string stale = CreateCopy(Guid.NewGuid().ToString("N"));
        string empty = CreateCopy(Guid.NewGuid().ToString("N"));
        File.Delete(Path.Combine(empty, "ProjectARVRPro.db"));
        string live = CreateCopy(Guid.NewGuid().ToString("N"), active: true);
        using var reader = File.Open(Path.Combine(live, "ProjectARVRPro.db"), FileMode.Open, FileAccess.Read, FileShare.None);
        string other = CreateCopy("_aggregate");
        string unmarked = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        string original = Path.Combine(_root, "feedback.zip");
        File.WriteAllText(original, "keep this feedback");
        foreach (string suffix in new[] { ".export.json", "-wal", "-shm", "-journal" })
            File.WriteAllText(Path.Combine(stale, "ProjectARVRPro.db" + suffix), "sidecar");

        var provider = new OfflineFileMaintenanceProvider(_root);
        var plan = provider.ScanIdleCopies();
        Assert.Equal(2, plan.Directories.Length);
        Assert.Equal(1, plan.EmptyCount);
        Assert.Equal(5, plan.Files.Count);
        Assert.Empty(plan.Files.Issues);
        string addedAfterScan = CreateCopy(Guid.NewGuid().ToString("N"));
        var result = provider.CleanupIdleCopies(plan);

        Assert.Equal(5, result.DeletedCount);
        Assert.Equal(plan.Files.Bytes, result.DeletedBytes);
        Assert.Empty(result.Issues);
        foreach (string removed in new[] { stale, empty })
        {
            Assert.False(Directory.Exists(removed));
            Assert.False(File.Exists(removed + ".owner.json"));
        }
        foreach (string kept in new[] { live, other, addedAfterScan })
        {
            Assert.True(File.Exists(Path.Combine(kept, "ProjectARVRPro.db")));
            Assert.True(File.Exists(kept + ".owner.json"));
        }
        Assert.True(Directory.Exists(unmarked));
        Assert.Equal("keep this feedback", File.ReadAllText(original));
    }

    [Fact]
    public void ManualCleanupRechecksOwnershipAndSkipsLockedAndUnrecognizedFiles()
    {
        string claimed = CreateCopy(Guid.NewGuid().ToString("N"));
        string locked = CreateCopy(Guid.NewGuid().ToString("N"));
        string mixed = CreateCopy(Guid.NewGuid().ToString("N"));
        var provider = new OfflineFileMaintenanceProvider(_root);
        var plan = provider.ScanIdleCopies();
        OfflineFileMaintenanceProvider.CreateImportDirectory(claimed);
        File.WriteAllText(Path.Combine(mixed, "notes.txt"), "keep");
        using var handle = File.Open(Path.Combine(locked, "ProjectARVRPro.db"), FileMode.Open, FileAccess.Read, FileShare.None);
        var result = provider.CleanupIdleCopies(plan);

        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(2, result.SkippedCount + result.FailedCount);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(mixed, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(claimed, "ProjectARVRPro.db")));
        Assert.True(File.Exists(Path.Combine(locked, "ProjectARVRPro.db")));
        Assert.All(new[] { claimed, locked, mixed }, directory => Assert.True(File.Exists(directory + ".owner.json")));
    }

    [Fact]
    public void OwnershipIsRecheckedWhenTheConfirmedFilesAreCleaned()
    {
        string directory = CreateCopy(Guid.NewGuid().ToString("N"));
        string[] knownFiles = new[] { "ProjectARVRPro.db", "FlowNodeRecords.db", "SocketMessages.db", "MsgRecords.db" }
            .SelectMany(name => new[] { name, name + ".export.json" })
            .Select(name => Path.Combine(directory, name)).ToArray();
        string unrelated = Path.Combine(directory, "unrelated.db");
        foreach (string path in knownFiles.Append(unrelated))
        {
            File.WriteAllText(path, "isolated offline file");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30));
        }
        var category = Assert.Single(new OfflineFileMaintenanceProvider(_root).GetCategories());
        var scan = category.Scan(7, null, CancellationToken.None);
        Assert.Equal(knownFiles, scan.Files.Select(file => file.FullPath));
        OfflineFileMaintenanceProvider.CreateImportDirectory(directory);
        Assert.Empty(category.Scan(7, scan, CancellationToken.None).Files);
        var result = category.Cleanup(scan, CancellationToken.None);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(knownFiles.Length, result.SkippedCount);
        Assert.All(knownFiles.Append(unrelated), path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidImportDiscardsOnlyItsOwnCacheCopy(bool isArchive)
    {
        Directory.CreateDirectory(_root);
        string cache = Path.Combine(_root, "cache");
        string valid = Path.Combine(_root, "valid.db");
        string invalid = Path.Combine(_root, "invalid.db");
        CreateDatabase(valid, """
            CREATE TABLE ObjectiveTestResultRecord(Id INTEGER PRIMARY KEY, SN TEXT, ResultId INTEGER, BatchId INTEGER, CreateTime TEXT, UpdateTime TEXT, TotalResult INTEGER);
            CREATE TABLE ARVRReuslt(Id INTEGER PRIMARY KEY, SN TEXT, BatchId INTEGER, Model TEXT, CreateTime TEXT, RunTime INTEGER);
            INSERT INTO ObjectiveTestResultRecord VALUES(1,'valid serial',1,1,'2026-09-10','2026-09-11',1);
            """);
        CreateDatabase(invalid, "CREATE TABLE Unrelated(Id INTEGER PRIMARY KEY);");
        File.WriteAllText(invalid + ".export.json", "{}");
        var opened = ArvrOfflineDataSource.Open(valid, cache);
        string owner = opened.DirectoryPath + ".owner.json";
        byte[] ownerBytes = File.ReadAllBytes(owner);

        string source = invalid;
        if (isArchive)
        {
            source = Path.Combine(_root, "invalid.zip");
            using var archive = ZipFile.Open(source, ZipArchiveMode.Create);
            archive.CreateEntryFromFile(invalid, "Database/ProjectARVRPro.db");
            archive.CreateEntryFromFile(invalid + ".export.json", "Database/ProjectARVRPro.db.export.json");
        }
        byte[] sourceBytes = File.ReadAllBytes(source);

        string metadata = invalid + ".export.json";
        File.SetAttributes(metadata, FileAttributes.ReadOnly);
        try
        {
            var error = Assert.Throws<InvalidDataException>(() => ArvrOfflineDataSource.Open(source, cache));
            Assert.Contains("ObjectiveTestResultRecord", error.Message, StringComparison.Ordinal);
            Assert.True(File.GetAttributes(metadata).HasFlag(FileAttributes.ReadOnly));
        }
        finally { File.SetAttributes(metadata, FileAttributes.Normal); }

        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
        Assert.Equal(opened.DirectoryPath, Assert.Single(Directory.EnumerateDirectories(cache)));
        Assert.Equal(owner, Assert.Single(Directory.EnumerateFiles(cache)));
        Assert.Equal(ownerBytes, File.ReadAllBytes(owner));
        Assert.Equal("valid serial", opened.Statistics.GetRecord(1)?.SN);

        static void CreateDatabase(string path, string sql)
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    private string CreateCopy(string name, bool active = false)
    {
        string directory = Path.Combine(_root, name);
        if (active) OfflineFileMaintenanceProvider.CreateImportDirectory(directory);
        else
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(directory + ".owner.json", JsonSerializer.Serialize(new { ProcessId = int.MaxValue, StartTimeUtcTicks = 1L }));
        }
        File.WriteAllText(Path.Combine(directory, "ProjectARVRPro.db"), "isolated database file");
        File.SetLastWriteTimeUtc(Path.Combine(directory, "ProjectARVRPro.db"), DateTime.UtcNow.AddDays(-30));
        Directory.SetCreationTimeUtc(directory, DateTime.UtcNow.AddDays(-30));
        return directory;
    }

    public void Dispose()
    {
        string root = Path.GetFullPath(_root), temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!root.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(root).StartsWith("ColorVisionOfflineMaintenanceTests-", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid isolated test root.");
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
