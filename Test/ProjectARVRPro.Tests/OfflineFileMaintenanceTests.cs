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

        var error = Assert.Throws<InvalidDataException>(() => ArvrOfflineDataSource.Open(source, cache));

        Assert.Contains("ObjectiveTestResultRecord", error.Message, StringComparison.Ordinal);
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
