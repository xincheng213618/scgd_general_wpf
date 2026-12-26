using Microsoft.Data.Sqlite;
using ProjectARVRPro.Offline;
using System.IO;
using System.IO.Compression;

namespace ProjectARVRPro.Tests;

public sealed class OfflineZipSelectionTests
{
    [Theory]
    [InlineData("")]
    [InlineData("Machine/Database/")]
    public void ImportSelectsSiblingDatabasesAndExactStatusEntries(string prefix)
    {
        var directory = Directory.CreateTempSubdirectory("cv-arvr-offline-zip-selection-");
        string project = Path.Combine(directory.FullName, "origin.db");
        string zip = Path.Combine(directory.FullName, "feedback.zip");
        string cache = Path.Combine(directory.FullName, "import");
        try
        {
            CreateProjectDatabase(project);
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(project, prefix + "projectarvrpro.db");
                WriteEntry(archive, "Other/NotProjectARVRPro.db", "ignored");
                WriteEntry(archive, "Other/FlowNodeRecords.db", "not a sibling");
                WriteEntry(archive, prefix.ToLowerInvariant() + "flownoderecords.DB", "sibling Flow");
                WriteEntry(archive, prefix + "MsgRecords.db", "sibling MQTT");
                WriteEntry(archive, prefix + "FlowNodeRecords.db.export.json", "first Flow status");
                WriteEntry(archive, prefix + "FlowNodeRecords.db.export.json", "duplicate Flow status");
                WriteEntry(archive, prefix + "msgrecords.db.export.json", "wrong case");
                WriteEntry(archive, prefix + "SocketMessages.db.export.json", "status without a database");
            }

            ArvrOfflineDataSource source = ArvrOfflineDataSource.Open(zip, cache);
            using (source.Retain())
            {
                Assert.Equal(zip, source.OriginalFilePath);
                Assert.Equal(new DateTime(2026, 11, 27), source.LatestDate);
                Assert.Equal(File.ReadAllBytes(project), File.ReadAllBytes(source.ProjectDatabasePath));
                Assert.Equal("sibling Flow", File.ReadAllText(Assert.IsType<string>(source.FlowDatabasePath)));
                Assert.Equal("sibling MQTT", File.ReadAllText(Assert.IsType<string>(source.MqttDatabasePath)));
                Assert.Null(source.SocketDatabasePath);
                Assert.Equal("first Flow status", File.ReadAllText(Path.Combine(source.DirectoryPath, "FlowNodeRecords.db.export.json")));
                Assert.Equal("status without a database", File.ReadAllText(Path.Combine(source.DirectoryPath, "SocketMessages.db.export.json")));
                Assert.False(File.Exists(Path.Combine(source.DirectoryPath, "MsgRecords.db.export.json")));
            }
            Assert.False(Directory.Exists(source.DirectoryPath));
            Assert.False(File.Exists(source.DirectoryPath + ".owner.json"));
            Assert.True(File.Exists(zip));
        }
        finally
        {
            TemporarySqliteFileCleanup.DeleteFiles([project, zip]);
            if (Directory.Exists(cache))
                Directory.Delete(cache);
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(true, "需包含一份 ProjectARVRPro.db")]
    [InlineData(false, "存在重复的 FlowNodeRecords.db")]
    public void ImportRejectsDuplicatesBeforeOpeningItsCache(bool duplicatesProject, string message)
    {
        var directory = Directory.CreateTempSubdirectory("cv-arvr-offline-zip-duplicates-");
        string zip = Path.Combine(directory.FullName, "feedback.zip");
        string cache = Path.Combine(directory.FullName, "import");
        try
        {
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntry("Database/ProjectARVRPro.db");
                if (duplicatesProject)
                    archive.CreateEntry("Elsewhere/PROJECTARVRPRO.DB");
                archive.CreateEntry("Database/MsgRecords.db");
                archive.CreateEntry("database/msgrecords.DB");
                archive.CreateEntry("Database/FlowNodeRecords.db");
                archive.CreateEntry("DATABASE/flownoderecords.db");
            }

            Assert.Contains(message, Assert.Throws<InvalidDataException>(() => ArvrOfflineDataSource.Open(zip, cache)).Message);
            Assert.False(Directory.Exists(cache));
        }
        finally
        {
            TemporarySqliteFileCleanup.DeleteFiles([zip]);
            directory.Delete();
        }
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(path).Open());
        writer.Write(content);
    }

    private static void CreateProjectDatabase(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE ObjectiveTestResultRecord(Id INTEGER PRIMARY KEY, SN TEXT, ResultId INTEGER, BatchId INTEGER, CreateTime TEXT, UpdateTime TEXT, TotalResult INTEGER);
            INSERT INTO ObjectiveTestResultRecord VALUES(1,'offline',1,1,'2026-11-26 23:59:52','2026-11-27 00:00:10',1);
            CREATE TABLE ARVRReuslt(Id INTEGER PRIMARY KEY, SN TEXT, BatchId INTEGER, Model TEXT, CreateTime TEXT, RunTime INTEGER);
            INSERT INTO ARVRReuslt VALUES(1,'offline',1,'flow','2026-11-26 23:59:52',71);
            """;
        command.ExecuteNonQuery();
    }
}
