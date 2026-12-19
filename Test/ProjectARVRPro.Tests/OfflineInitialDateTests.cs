using Microsoft.Data.Sqlite;
using ProjectARVRPro.Offline;
using System.IO;

namespace ProjectARVRPro.Tests;

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class OfflineInitialDateTests
{
    private static readonly DateTime CompletedDay = new(2026, 9, 16);
    private static readonly DateTime InterruptedDay = new(2026, 9, 17);

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void InterruptedBatchDoesNotHideTheLatestVisibleBatch(int? finalized)
    {
        using var fixture = new OfflineFiles(finalized, includeCompletedBatch: true);
        ArvrOfflineDataSource source = fixture.Open();

        Assert.Equal(CompletedDay, source.LatestDate);
        Assert.Equal("completed", Assert.Single(source.Statistics.QueryRecordPage(new()
        {
            From = source.LatestDate,
            ToExclusive = source.LatestDate.AddDays(1),
        }).Rows).SN);
    }

    [Fact]
    public void FeedbackWithOnlyAnInterruptedBatchOpensTheRecordedFlows()
    {
        using var fixture = new OfflineFiles(null, includeCompletedBatch: false);
        ArvrOfflineDataSource source = fixture.Open();

        Assert.Equal(InterruptedDay, source.LatestDate);
        Assert.Equal("interrupted", Assert.Single(source.Statistics.QueryFlowPage(new()
        {
            From = source.LatestDate,
            ToExclusive = source.LatestDate.AddDays(1),
        }).Rows).SN);
    }

    private sealed class OfflineFiles : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cv-arvr-initial-date-");

        internal OfflineFiles(int? finalized, bool includeCompletedBatch)
        {
            string path = Path.Combine(_directory.FullName, "ProjectARVRPro.db");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE ObjectiveTestResultRecord(Id INTEGER PRIMARY KEY,SN TEXT,ResultId INTEGER,BatchId INTEGER,CreateTime TEXT,UpdateTime TEXT,TotalResult INTEGER,IsFinalized INTEGER);
                CREATE TABLE ARVRReuslt(Id INTEGER PRIMARY KEY,SN TEXT,BatchId INTEGER,Model TEXT,CreateTime TEXT,RunTime INTEGER,Result INTEGER);
                INSERT INTO ObjectiveTestResultRecord VALUES(2,'interrupted',2,20,'2026-09-17 11:59:50','2026-09-17 12:00:00',0,0);
                INSERT INTO ARVRReuslt VALUES(2,'interrupted',20,'PG','2026-09-17 12:00:00',1000,0);
                """;
            command.ExecuteNonQuery();
            if (includeCompletedBatch)
            {
                command.CommandText = """
                    INSERT INTO ObjectiveTestResultRecord VALUES(1,'completed',1,10,'2026-09-16 11:59:50','2026-09-16 12:00:00',1,@finalized);
                    INSERT INTO ARVRReuslt VALUES(1,'completed',10,'PG','2026-09-16 12:00:00',1000,1);
                    """;
                command.Parameters.AddWithValue("@finalized", (object?)finalized ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
        }

        internal ArvrOfflineDataSource Open() => ArvrOfflineDataSource.Open(_directory.FullName, Path.Combine(_directory.FullName, "cache"));

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
