using Microsoft.Data.Sqlite;
using SqlSugar;
using System.IO;
using System.Text.Json;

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

            using var readyToUpgrade = new Barrier(2);
            await Task.WhenAll(Task.Run(Upgrade), Task.Run(Upgrade));

            using SqlSugarClient verify = CreateClient(databasePath);
            Assert.Equal(1, verify.Queryable<ProjectARVRReuslt>().Count());
            Assert.Equal(1, verify.Queryable<ObjectiveTestResultRecord>().Count());
            Assert.Equal(1, verify.Ado.GetInt("SELECT COUNT(*) FROM pragma_table_info('ARVRReuslt') WHERE name='ViewResultJsonGzip'"));
            Assert.Equal(1, verify.Ado.GetInt("SELECT COUNT(*) FROM pragma_table_info('ObjectiveTestResultRecord') WHERE name='ObjectiveTestResultJsonGzip'"));

            void Upgrade()
            {
                using SqlSugarClient client = CreateClient(databasePath);
                Assert.True(readyToUpgrade.SignalAndWait(TimeSpan.FromSeconds(10)));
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
                // An incompatible schema object blocks the boundary-table upgrade after the payload columns are added.
                setup.Ado.ExecuteCommand($"CREATE VIEW \"{ResultFlowBoundaries.TableName}\" AS SELECT 1 AS \"Id\";");
            }

            using (SqlSugarClient interrupted = CreateClient(databasePath))
            {
                Assert.Throws<SqliteException>(() => ResultSqliteSchema.EnsureCreated(interrupted));
            }

            using SqlSugarClient retry = CreateClient(databasePath);
            const string columnsSql = "SELECT COUNT(*) FROM pragma_table_info('ARVRReuslt') WHERE name IN ('ObjectiveSessionKey', 'ViewResultJsonGzip')";
            Assert.Equal(0, retry.Ado.GetInt(columnsSql));
            retry.Ado.ExecuteCommand($"DROP VIEW \"{ResultFlowBoundaries.TableName}\";");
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

            using (SqlSugarClient db = CreateClient(databasePath))
            {
                Assert.False(HasIndexPrefix(db, "ARVRReuslt", "BatchId"));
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

                Assert.True(HasIndexPrefix(db, "ARVRReuslt", "BatchId"));
                Assert.True(HasIndexPrefix(db, "ARVRReuslt", "ObjectiveSessionKey", "SN")
                    || HasIndexPrefix(db, "ARVRReuslt", "SN", "ObjectiveSessionKey"));
                Assert.True(HasIndexPrefix(db, "ARVRReuslt", "SN", "CreateTime"));
                Assert.True(HasIndexPrefix(db, "ObjectiveTestResultRecord", "UpdateTime")
                    || HasIndexPrefix(db, "ObjectiveTestResultRecord", "IsFinalized", "UpdateTime"));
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

    private static bool HasIndexPrefix(SqlSugarClient db, string table, params string[] columns)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM pragma_index_list(@Table) AS idx
                CROSS JOIN pragma_index_info(idx.name) AS actual
                JOIN json_each(@Columns) AS expected ON actual.seqno = expected.key AND actual.name = expected.value
                GROUP BY idx.name
                HAVING COUNT(*) = json_array_length(@Columns)
            );
            """;
        return db.Ado.GetInt(sql, new SugarParameter("@Table", table),
            new SugarParameter("@Columns", JsonSerializer.Serialize(columns))) == 1;
    }
}
