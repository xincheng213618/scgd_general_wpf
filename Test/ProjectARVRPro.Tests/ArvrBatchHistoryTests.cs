using ColorVision.Engine;
using Microsoft.Data.Sqlite;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class ArvrBatchHistoryTests
{
    [Theory]
    [InlineData("expected-code", "expected-code", "expected-name", true)]
    [InlineData("expected-code", "stale-code", "expected-name", false)]
    [InlineData("", "stored-code", "expected-name", true)]
    [InlineData("", "stored-code", "another-name", false)]
    public void StoredBatchIdentityMustMatchBeyondTheNumericId(string resultCode, string batchCode, string batchName, bool matches)
    {
        var result = new ProjectARVRReuslt { BatchId = 7, Code = resultCode, SN = "expected-name" };
        var batch = new MeasureBatchModel { Id = 7, Code = batchCode, Name = batchName };
        Assert.Same(matches ? batch : null, ArvrBatchHistory.Resolve(result, id =>
        {
            Assert.Equal(7, id);
            return batch;
        }));
    }

    [Fact]
    public void DatabaseKeyDistinguishesTargetsAndDoesNotDependOnCredentials()
    {
        static SqlSugarClient Open(string host, int port, string schema, string user) => new(new ConnectionConfig
        {
            ConnectionString = $"Server={host};Port={port};Database={schema};User ID={user};Password=synthetic-password",
            DbType = DbType.MySql,
            IsAutoCloseConnection = true,
        });

        string? key = ArvrBatchHistory.GetDatabaseKey(() => Open("original.invalid", 3317, "results", "operator"));
        Assert.NotNull(key);
        Assert.Equal(key, ArvrBatchHistory.GetDatabaseKey(() => Open("ORIGINAL.INVALID", 3317, "results", "reviewer")));
        Assert.NotEqual(key, ArvrBatchHistory.GetDatabaseKey(() => Open("replacement.invalid", 3317, "results", "operator")));
        Assert.NotEqual(key, ArvrBatchHistory.GetDatabaseKey(() => Open("original.invalid", 3318, "results", "operator")));
        Assert.NotEqual(key, ArvrBatchHistory.GetDatabaseKey(() => Open("original.invalid", 3317, "other_results", "operator")));
        Assert.Null(ArvrBatchHistory.GetDatabaseKey(() => Open("original.invalid,replacement.invalid", 3317, "results", "operator")));
    }

    [Fact]
    public void ReplayOnlyReusesAStoredResultFromTheSameDatabaseAndBatchEvenAfterReopen()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-arvr-replay-{Guid.NewGuid():N}.db");
        try
        {
            const string flow = "defect-inspection";
            var batch = new MeasureBatchModel { Id = 17, Code = "shared-batch", Name = "shared-product" };
            const string originalKey = "DB-A";
            const string replacementKey = "DB-B";
            ProjectARVRReuslt MakeResult(string? key, bool passed) => new()
            {
                BatchId = batch.Id, Code = batch.Code, Model = flow, SN = batch.Name, BatchDatabaseKey = key, Result = passed,
            };

            using (var write = new ViewResultManager(path, new ViewResultManagerConfig()))
            {
                write.Save(MakeResult(originalKey, false), readMeasureResults: id => [new MeasureResultImgModel
                {
                    BatchId = id, ImgFrameInfo = "{\"width\":14,\"height\":18}",
                }]);
                write.Save(MakeResult(replacementKey, true), readMeasureResults: _ => []);
                write.Save(MakeResult(null, true), readMeasureResults: _ => []);
            }

            using var read = new ViewResultManager(path, new ViewResultManagerConfig { Count = 1 });
            var original = Assert.IsType<ProjectARVRReuslt>(read.FindByOwnedBatch(batch, flow, originalKey));
            Assert.False(original.Result);
            Assert.Equal(14, original.ImageWidth);
            Assert.Equal(18, original.ImageHeight);
            var replacement = Assert.IsType<ProjectARVRReuslt>(read.FindByOwnedBatch(batch, flow, replacementKey));
            Assert.True(replacement.Result);
            Assert.Null(replacement.ImageWidth);
            Assert.Null(read.FindByOwnedBatch(batch, flow, null));
            Assert.Null(read.FindByOwnedBatch(batch, "other-flow", originalKey));
            Assert.Null(read.FindByOwnedBatch(new MeasureBatchModel { Id = batch.Id, Code = "different-code" }, flow, originalKey));
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={path};Default Timeout=5");
            SqliteConnection.ClearPool(pool);
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    [Fact]
    public void ObjectiveDetailsKeepInterleavedSessionsAndLegacyStepsSeparate()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-arvr-ownership-{Guid.NewGuid():N}.db");
        const string serial = "same-serial";
        try
        {
            using var manager = new ViewResultManager(path, new ViewResultManagerConfig());
            int earlierLegacy = SaveStep(serial);
            int earlierLegacyGroup = SaveGroup(earlierLegacy);
            int firstLegacy = SaveStep(serial);
            int firstA = SaveStep(serial);
            int groupA = SaveGroup(firstA);
            int onlyB = SaveStep(serial);
            int groupB = SaveGroup(onlyB);
            int lastA = SaveStep(serial);
            SaveGroup(lastA, groupA);
            int lastLegacy = SaveStep(serial);
            int legacyGroup = SaveGroup(lastLegacy);
            int mismatchedSerial = SaveStep("another-serial");
            int afterSummaryA = SaveStep(serial);

            string sessionA = Guid.NewGuid().ToString("N");
            string sessionB = Guid.NewGuid().ToString("N");
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                db.Open();
                EnsureKeyColumn("ARVRReuslt");
                EnsureKeyColumn("ObjectiveTestResultRecord");
                SetSession("ObjectiveTestResultRecord", groupA, sessionA);
                SetSession("ObjectiveTestResultRecord", groupB, sessionB);
                SetSession("ARVRReuslt", firstA, sessionA);
                SetSession("ARVRReuslt", lastA, sessionA);
                SetSession("ARVRReuslt", mismatchedSerial, sessionA);
                SetSession("ARVRReuslt", afterSummaryA, sessionA);
                SetSession("ARVRReuslt", onlyB, sessionB);
                using var archive = db.CreateCommand();
                archive.CommandText = "INSERT INTO ObjectiveResultFlowBoundary(Id,SN,ResultId) VALUES ($id,$sn,$step)";
                archive.Parameters.AddWithValue("$id", groupB);
                archive.Parameters.AddWithValue("$sn", serial);
                archive.Parameters.AddWithValue("$step", onlyB);
                archive.ExecuteNonQuery();

                void EnsureKeyColumn(string table)
                {
                    using var command = db.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name='ObjectiveSessionKey'";
                    command.Parameters.AddWithValue("$table", table);
                    if ((long)command.ExecuteScalar()! != 0) return;
                    command.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"ObjectiveSessionKey\" TEXT";
                    command.ExecuteNonQuery();
                }

                void SetSession(string table, int id, string session)
                {
                    using var command = db.CreateCommand();
                    command.CommandText = $"UPDATE \"{table}\" SET \"ObjectiveSessionKey\"=$session WHERE \"Id\"=$id";
                    command.Parameters.AddWithValue("$session", session);
                    command.Parameters.AddWithValue("$id", id);
                    Assert.Equal(1, command.ExecuteNonQuery());
                }
            }

            Assert.Equal(new[] { firstA, lastA, afterSummaryA }, manager.GetObjectiveTestFlowResults(groupA).Select(step => step.Id));
            Assert.Equal(new[] { onlyB }, manager.GetObjectiveTestFlowResults(groupB).Select(step => step.Id));
            Assert.Equal(new[] { firstLegacy, lastLegacy }, manager.GetObjectiveTestFlowResults(legacyGroup).Select(step => step.Id));
            Assert.Equal(new[] { earlierLegacy }, manager.GetObjectiveTestFlowResults(earlierLegacyGroup).Select(step => step.Id));

            int SaveStep(string sn)
            {
                var step = new ProjectARVRReuslt { SN = sn, Model = "measurement" };
                manager.Save(step);
                return step.Id;
            }

            int SaveGroup(int stepId, int groupId = 0) => manager.SaveObjectiveTestResult(groupId,
                new ProjectARVRReuslt { Id = stepId, SN = serial, Model = "measurement" }, new ObjectiveTestResult());
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={path};Default Timeout=5");
            SqliteConnection.ClearPool(pool);
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }
}
