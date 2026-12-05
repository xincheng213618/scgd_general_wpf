using Microsoft.Data.Sqlite;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class ResultSqliteIndexTests
{
    [Fact]
    public async Task ConcurrentInitializersAddMissingPayloadColumnsOnceAndKeepTheExistingRows()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro-ConcurrentSchema-");
        string databasePath = Path.Combine(directory.FullName, "ProjectARVRPro.db");
        try
        {
            using (SqlSugarClient setup = CreateClient(databasePath))
            {
                setup.CodeFirst.InitTables<ProjectARVRReuslt, ObjectiveTestResultRecord>();
                int stepId = setup.Insertable(new ProjectARVRReuslt { SN = "legacy" }).ExecuteReturnIdentity();
                setup.Insertable(new ObjectiveTestResultRecord { SN = "legacy", ResultId = stepId }).ExecuteCommand();
            }

            using var concurrentAlter = new Barrier(2);
            int additions = 0;
            await Task.WhenAll(Task.Run(Upgrade), Task.Run(Upgrade));

            Assert.Equal(1, additions);
            using SqlSugarClient verify = CreateClient(databasePath);
            Assert.Equal(1, verify.Queryable<ProjectARVRReuslt>().Count());
            Assert.Equal(1, verify.Queryable<ObjectiveTestResultRecord>().Count());
            Assert.Equal(1, verify.Ado.GetInt("SELECT COUNT(*) FROM pragma_table_info('ARVRReuslt') WHERE name='ViewResultJsonGzip'"));
            Assert.Equal(1, verify.Ado.GetInt("SELECT COUNT(*) FROM pragma_table_info('ObjectiveTestResultRecord') WHERE name='ObjectiveTestResultJsonGzip'"));

            void Upgrade()
            {
                using SqlSugarClient client = CreateClient(databasePath);
                client.Aop.OnLogExecuting = (sql, _) =>
                {
                    if (!sql.Contains("ADD COLUMN \"ViewResultJsonGzip\"", StringComparison.OrdinalIgnoreCase))
                        return;
                    Interlocked.Increment(ref additions);
                    // Let a second initializer that has already read the old schema reach the same write.
                    concurrentAlter.SignalAndWait(TimeSpan.FromSeconds(2));
                };
                ResultSqliteSchema.EnsureCreated(client);
            }
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void FailedSchemaUpgradeRollsBackEarlierChangesAndCanBeRetried()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro-SchemaRetry-");
        string databasePath = Path.Combine(directory.FullName, "ProjectARVRPro.db");
        try
        {
            using (SqlSugarClient setup = CreateClient(databasePath))
            {
                setup.CodeFirst.InitTables<ProjectARVRReuslt, ObjectiveTestResultRecord>();
                setup.Insertable(new ProjectARVRReuslt { SN = "legacy" }).ExecuteCommand();
                setup.Ado.ExecuteCommand("ALTER TABLE \"ARVRReuslt\" DROP COLUMN \"ObjectiveSessionKey\"");
                setup.Ado.ExecuteCommand("CREATE TABLE \"IX_ARVRReuslt_ObjectiveSessionKey_SN_Id\" (\"Id\" INTEGER)");
            }

            using (SqlSugarClient interrupted = CreateClient(databasePath))
            {
                Assert.Contains("IX_ARVRReuslt_ObjectiveSessionKey_SN_Id", Assert.Throws<SqliteException>(
                    () => ResultSqliteSchema.EnsureCreated(interrupted)).Message);
            }

            using SqlSugarClient retry = CreateClient(databasePath);
            const string columnsSql = "SELECT COUNT(*) FROM pragma_table_info('ARVRReuslt') WHERE name IN ('ObjectiveSessionKey', 'ViewResultJsonGzip')";
            Assert.Equal(0, retry.Ado.GetInt(columnsSql));
            retry.Ado.ExecuteCommand("DROP TABLE \"IX_ARVRReuslt_ObjectiveSessionKey_SN_Id\"");
            ResultSqliteSchema.EnsureCreated(retry);
            Assert.Equal(2, retry.Ado.GetInt(columnsSql));
            Assert.Null(Assert.Single(retry.Queryable<ProjectARVRReuslt>().ToList()).ObjectiveSessionKey);
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void OpeningExistingResultDatabaseAddsIndexesWithoutChangingRows()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"ProjectARVRPro.Indexes.{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string databasePath = Path.Combine(directory, "ProjectARVRPro.db");

        try
        {
            int latestId;
            using (SqlSugarClient db = CreateClient(databasePath))
            {
                db.CodeFirst.InitTables<ProjectARVRReuslt, ObjectiveTestResultRecord>();
                db.Insertable(new ProjectARVRReuslt { BatchId = 42, SN = "SN-OLD", Model = "MTF" }).ExecuteCommand();
                latestId = db.Insertable(new ProjectARVRReuslt { BatchId = 42, SN = "SN-OLD", Model = "White" }).ExecuteReturnIdentity();
                db.Insertable(new ProjectARVRReuslt { BatchId = 7, SN = "SN-OTHER", Model = "MTF" }).ExecuteCommand();
                db.Insertable(new ObjectiveTestResultRecord { SN = "SN-OLD", ResultId = latestId }).ExecuteCommand();
                db.Ado.ExecuteCommand("""
                    ALTER TABLE "ARVRReuslt" DROP COLUMN "ObjectiveSessionKey";
                    ALTER TABLE "ObjectiveTestResultRecord" DROP COLUMN "ObjectiveSessionKey";
                    """);
            }

            using (SqliteConnection connection = new($"Data Source={databasePath};Pooling=False"))
            {
                connection.Open();
                Assert.Equal("SCAN ARVRReuslt", QueryPlan(connection, 42));
            }

            using (SqlSugarClient db = CreateClient(databasePath))
            {
                ResultSqliteSchema.EnsureCreated(db);
                ResultSqliteSchema.EnsureCreated(db);
                Assert.Equal(3, db.Queryable<ProjectARVRReuslt>().Count());
                Assert.All(db.Queryable<ProjectARVRReuslt>().ToList(), row => Assert.Null(row.ObjectiveSessionKey));
                ObjectiveTestResultRecord summary = Assert.Single(db.Queryable<ObjectiveTestResultRecord>().ToList());
                Assert.Equal(latestId, summary.ResultId);
                Assert.Null(summary.ObjectiveSessionKey);
                Assert.Equal(latestId, db.Queryable<ProjectARVRReuslt>()
                    .Where(row => row.BatchId == 42)
                    .OrderBy(row => row.Id, OrderByType.Desc)
                    .First().Id);
            }

            using (SqliteConnection connection = new($"Data Source={databasePath};Pooling=False"))
            {
                connection.Open();
                Assert.Contains("IX_ARVRReuslt_BatchId", QueryPlan(connection, 42), StringComparison.Ordinal);
                using var sessionPlan = connection.CreateCommand();
                sessionPlan.CommandText = """
                    EXPLAIN QUERY PLAN SELECT "Id" FROM "ARVRReuslt"
                    WHERE "ObjectiveSessionKey" = 'session' AND "SN" = 'SN-OLD' ORDER BY "Id";
                    """;
                using (var plan = sessionPlan.ExecuteReader())
                {
                    Assert.True(plan.Read());
                    Assert.Contains("IX_ARVRReuslt_ObjectiveSessionKey_SN_Id", plan.GetString(3), StringComparison.Ordinal);
                }
                using SqliteCommand columnCommand = connection.CreateCommand();
                columnCommand.CommandText = "PRAGMA index_info('IX_ARVRReuslt_BatchId');";
                using SqliteDataReader reader = columnCommand.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal("BatchId", reader.GetString(2));
                Assert.False(reader.Read());
            }
        }
        finally
        {
            foreach (string file in Directory.GetFiles(directory))
                File.Delete(file);
            Directory.Delete(directory);
        }
    }

    private static SqlSugarClient CreateClient(string databasePath) => new(new ConnectionConfig
    {
        ConnectionString = $"Data Source={databasePath};Pooling=False",
        DbType = SqlSugar.DbType.Sqlite,
        IsAutoCloseConnection = true,
        InitKeyType = InitKeyType.Attribute,
    });

    private static string QueryPlan(SqliteConnection connection, int batchId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT \"Id\" FROM \"ARVRReuslt\" WHERE \"BatchId\" = $batchId ORDER BY \"Id\" DESC LIMIT 1;";
        command.Parameters.AddWithValue("$batchId", batchId);
        using SqliteDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return reader.GetString(3);
    }
}
