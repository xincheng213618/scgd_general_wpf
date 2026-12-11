using ColorVision.Engine;
using Microsoft.Data.Sqlite;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class ArvrBatchHistoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactFlowHistoryCanUseMessagesWithoutAMatchingJournalRun(bool hasJournal)
    {
        var directory = Directory.CreateTempSubdirectory("cv-arvr-flow-lookup-");
        try
        {
            string path = Path.Combine(directory.FullName, "FlowNodeRecords.db");
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE FlowNodeMessage(id INTEGER PRIMARY KEY, batch_id INTEGER, serial_number TEXT COLLATE NOCASE);
                INSERT INTO FlowNodeMessage VALUES(1, 7, 'Exact-Code'), (2, 7, 'Exact-Code'), (3, 8, 'other-code');
                """;
            command.ExecuteNonQuery();
            if (hasJournal)
            {
                command.CommandText = """
                    CREATE TABLE FlowRunRecord(id INTEGER PRIMARY KEY, batch_id INTEGER, serial_number TEXT COLLATE NOCASE);
                    INSERT INTO FlowRunRecord VALUES(1, 7, 'exact-code'), (2, 7, 'exact-code');
                    """;
                command.ExecuteNonQuery();
            }

            Assert.Equal("Exact-Code", ArvrFlowAnalysisHistory.ResolveSerialNumber(path, new() { BatchId = 7, Code = "Exact-Code" }));
            Assert.Contains("没有", Assert.Throws<InvalidDataException>(
                () => ArvrFlowAnalysisHistory.ResolveSerialNumber(path, new() { BatchId = 8, Code = "Exact-Code" })).Message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyFlowHistoryDistinguishesRepeatedDetailsFromAmbiguousFlowRuns(bool indexed)
    {
        var directory = Directory.CreateTempSubdirectory("cv-arvr-legacy-flow-lookup-");
        string path = Path.Combine(directory.FullName, "FlowNodeRecords.db");
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE FlowRunRecord(batch_id INTEGER, serial_number TEXT COLLATE NOCASE);
                CREATE TABLE FlowNodeRecord(batch_id INTEGER, serial_number TEXT COLLATE NOCASE);
                CREATE TABLE FlowNodeMessage(batch_id INTEGER, serial_number TEXT COLLATE NOCASE);
                INSERT INTO FlowRunRecord VALUES
                    (7, 'Component__0715'), (8, 'Component__0715'), (8, 'Component__0715'), (10, 'Component__0715');
                INSERT INTO FlowNodeRecord VALUES
                    (7, 'Component__0715'), (7, 'Component__0715'), (7, NULL),
                    (9, 'Component__Alpha'), (9, 'Component__alpha');
                INSERT INTO FlowNodeMessage VALUES
                    (7, 'Component__0715'), (7, 'Component__0715'), (7, 'component__OTHER'),
                    (10, 'Component__Other'), (11, 'Component__0715'), (11, 'Component__0715');
                """;
            command.ExecuteNonQuery();
            if (indexed)
            {
                command.CommandText = """
                    CREATE INDEX lookup_runs ON FlowRunRecord(batch_id, serial_number);
                    CREATE INDEX lookup_nodes ON FlowNodeRecord(batch_id, serial_number);
                    CREATE INDEX lookup_messages ON FlowNodeMessage(batch_id, serial_number);
                    """;
                command.ExecuteNonQuery();
            }

            string Resolve(int id) => ArvrFlowAnalysisHistory.ResolveSerialNumber(path, new() { BatchId = id, SN = "Component?" });
            Assert.Equal("Component__0715", Resolve(7));
            Assert.Equal("Component__0715", Resolve(11));
            Assert.Contains("没有", Assert.Throws<InvalidDataException>(() => Resolve(12)).Message);
            foreach (int ambiguous in new[] { 8, 9, 10 })
                Assert.Contains("多个流程运行", Assert.Throws<InvalidDataException>(() => Resolve(ambiguous)).Message);
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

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
    public void CapturedImagesKeepBatchOwnershipAndOrderingInOneStatement()
    {
        var directory = Directory.CreateTempSubdirectory("cv-arvr-captured-images-");
        string path = Path.Combine(directory.FullName, "batch.db");
        DateTime capturedAt = new(2026, 11, 9, 16, 52, 45);
        try
        {
            using (var db = OpenDatabase())
            {
                db.CodeFirst.InitTables<MeasureResultImgModel>();
                db.Ado.ExecuteCommand("""
                    CREATE TABLE t_scgd_measure_batch(id INTEGER PRIMARY KEY, name TEXT COLLATE NOCASE, code TEXT, create_date TEXT);
                    INSERT INTO t_scgd_measure_batch VALUES
                        (7, 'Sample', 'it''s-code', '2026-11-09 16:52:45'),
                        (8, 'Other', 'it''s-code', '2026-11-09 16:52:45'),
                        (9, 'Empty', 'no-images', '2026-11-09 16:52:45'),
                        (10, 'Legacy', NULL, NULL);
                    INSERT INTO t_scgd_measure_result_img(id, batch_id, z_index, file_url, file_data, create_date) VALUES
                        (4, 7, 0, 'focus.png', '{"width":120,"height":80}', '2026-11-09 16:52:45'),
                        (2, 7, 4, 'primary.png', '{"width":5544,"height":3692}', '2026-11-09 16:52:45'),
                        (1, 8, 0, 'other.png', '{}', '2026-11-09 16:52:45'),
                        (3, 99, 0, 'orphan.png', '{}', '2026-11-09 16:52:45'),
                        (5, 10, 0, 'legacy.png', '{}', '2026-11-09 16:52:45');
                    """);
            }

            var exact = Read(new() { Id = 7, Code = "it's-code", Name = "ignored" });
            Assert.Equal([2, 4], exact.Select(image => image.Id));
            Assert.Equal("primary.png", exact[0].FileUrl);
            Assert.Equal("""{"width":5544,"height":3692}""", exact[0].ImgFrameInfo);
            Assert.Equal(4, exact[0].ZIndex);
            Assert.Empty(Read(new() { Id = 7, Code = "other-code", Name = "Sample", CreateDate = capturedAt }));
            Assert.Empty(Read(new() { Id = 99, Code = "it's-code" }));
            Assert.Empty(Read(new() { Id = 9, Code = "no-images" }));

            Assert.Equal([2, 4], Read(new() { Id = 7, Code = " ", Name = "sample", CreateDate = capturedAt }).Select(image => image.Id));
            Assert.Empty(Read(new() { Id = 8, Name = "Sample", CreateDate = capturedAt }));
            Assert.Empty(Read(new() { Id = 7, Name = "Sample", CreateDate = capturedAt.AddSeconds(1) }));
            Assert.Empty(Read(new() { Id = 7, Name = "Sample", CreateDate = null }));
            Assert.Equal(5, Assert.Single(Read(new() { Id = 10, Name = "Legacy", CreateDate = null })).Id);
            Assert.Empty(Read(new() { Id = 10, Name = "Legacy", CreateDate = capturedAt }));
            Assert.Empty(Read(new() { Id = 0, Code = "it's-code" }, commands: 0));
            Assert.Empty(Read(new() { Id = 7, Name = " " }, commands: 0));

            var owner = new MeasureBatchModel { Id = 7, Code = "it's-code" };
            var stale = new MeasureBatchModel { Id = 7, Code = "other-code" };
            using (var db = OpenDatabase())
                db.Ado.ExecuteCommand("ALTER TABLE t_scgd_measure_result_img DROP COLUMN file_data;");
            Assert.Empty(Read(stale, commands: 2));
            Assert.Contains("no such column", Assert.Throws<SqliteException>(() => Read(owner)).Message);

            using (var db = OpenDatabase())
                db.Ado.ExecuteCommand("DROP TABLE t_scgd_measure_result_img;");
            Assert.Empty(Read(stale, commands: 2));
            Assert.Contains("no such table: t_scgd_measure_result_img", Assert.Throws<SqliteException>(() => Read(owner)).Message);
        }
        finally
        {
            TemporarySqliteFileCleanup.DeleteFiles([path]);
            directory.Delete();
        }

        IReadOnlyList<MeasureResultImgModel> Read(MeasureBatchModel batch, int commands = 1)
        {
            int executed = 0;
            var images = ArvrBatchHistory.ReadCapturedImages(batch, () =>
            {
                SqlSugarClient db = OpenDatabase();
                db.Aop.OnLogExecuting = (_, _) => executed++;
                return db;
            });
            Assert.Equal(commands, executed);
            return images;
        }

        SqlSugarClient OpenDatabase() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });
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
            Assert.Null(read.FindByOwnedBatch(batch, flow, originalKey.ToLowerInvariant()));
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
    public void ReplayRollsBackStepAndPublicationWhenSummaryPayloadFailsAndCanRetry()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        var (batch, result, objective) = CreateReplay("retry");
        db.Ado.ExecuteCommand("""
            CREATE TRIGGER reject_replay_summary BEFORE UPDATE OF "ObjectiveTestResultJsonGzip" ON "ObjectiveTestResultRecord"
            BEGIN SELECT RAISE(ABORT, 'replay summary rejected'); END;
            """);

        Assert.Contains("replay summary rejected", Assert.ThrowsAny<Exception>(
            () => manager.SaveReplayedBatch(result, objective, _ => [])).Message);
        Assert.Equal(0, result.Id);
        Assert.Empty(manager.ViewResluts);
        Assert.Null(manager.FindByOwnedBatch(batch, result.Model, result.BatchDatabaseKey));
        Assert.False(db.Queryable<ProjectARVRReuslt>().Any());
        Assert.False(db.Queryable<ObjectiveTestResultRecord>().Any());

        db.Ado.ExecuteCommand("DROP TRIGGER reject_replay_summary;");
        Assert.Same(result, manager.SaveReplayedBatch(result, objective, _ => []));
        Assert.Same(result, Assert.Single(manager.ViewResluts));
        Assert.Equal(result.ViewResultJson, ResultJsonPayloadStorage.LoadViewResultJson(db, result.Id));
        ObjectiveTestResultRecord saved = Assert.Single(db.Queryable<ObjectiveTestResultRecord>().ToList());
        Assert.False(saved.IsFinalized);
        Assert.Equal(result.Id, saved.ResultId);
        Assert.Equal(result.ObjectiveSessionKey, saved.ObjectiveSessionKey);
        Assert.Equal(Newtonsoft.Json.JsonConvert.SerializeObject(objective), ResultJsonPayloadStorage.LoadObjectiveTestResultJson(db, saved.Id));
        Assert.Equal(0, manager.StatisticsStore.QueryRecordPage(new ResultStatisticsQuery
        {
            From = DateTime.MinValue, ToExclusive = DateTime.MaxValue,
        }).TotalCount);
    }

    [Fact]
    public async Task InterleavedReplaySavesReuseTheSamePersistedIdentityAcrossManagers()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        using var firstManager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var secondManager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        var (batch, first, firstObjective) = CreateReplay("first");
        var (_, second, secondObjective) = CreateReplay("second");
        Assert.NotEqual(first.ObjectiveSessionKey, second.ObjectiveSessionKey);
        Assert.Null(firstManager.FindByOwnedBatch(batch, first.Model, first.BatchDatabaseKey));
        Assert.Null(secondManager.FindByOwnedBatch(batch, second.Model, second.BatchDatabaseKey));

        ProjectARVRReuslt[] results = await Task.WhenAll(
            Task.Run(() => firstManager.SaveReplayedBatch(first, firstObjective, _ => [])),
            Task.Run(() => secondManager.SaveReplayedBatch(second, secondObjective, _ => [])));

        using var db = database.CreateClient();
        ProjectARVRReuslt saved = Assert.Single(db.Queryable<ProjectARVRReuslt>().ToList());
        ObjectiveTestResultRecord summary = Assert.Single(db.Queryable<ObjectiveTestResultRecord>().ToList());
        Assert.All(results, item => Assert.Equal(saved.Id, item.Id));
        Assert.Equal(saved.Id, summary.ResultId);
        Assert.Equal(saved.ObjectiveSessionKey, summary.ObjectiveSessionKey);
        Assert.Equal(saved.ObjectiveSessionKey == first.ObjectiveSessionKey ? first.ViewResultJson : second.ViewResultJson,
            ResultJsonPayloadStorage.LoadViewResultJson(db, saved.Id));
        Assert.Equal(saved.Msg, summary.Msg);
        Assert.False(summary.IsFinalized);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReplayReusesAnExistingStepWithoutChangingOrInventingItsSummary(bool keyed, bool finalized)
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        var (_, oldStep, oldObjective) = CreateReplay("saved");
        if (!keyed) oldStep.ObjectiveSessionKey = null;
        manager.Save(oldStep, readMeasureResults: _ => []);
        if (finalized)
        {
            var snapshot = ObjectiveTestResultRecord.Create(oldStep, oldObjective);
            snapshot.Id = manager.SaveObjectiveTestResult(0, oldStep, oldObjective, timing: null);
            Assert.Equal(1, manager.FinalizeObjectiveTestResult(snapshot, DateTime.Now));
        }
        var (_, incoming, objective) = CreateReplay("replayed");

        ProjectARVRReuslt selected = manager.SaveReplayedBatch(incoming, objective, _ => []);

        using var db = database.CreateClient();
        Assert.Equal(oldStep.Id, selected.Id);
        Assert.Equal(oldStep.ObjectiveSessionKey, selected.ObjectiveSessionKey);
        Assert.Equal(oldStep.ViewResultJson, ResultJsonPayloadStorage.LoadViewResultJson(db, selected.Id));
        Assert.Equal(oldStep.Msg, Assert.Single(db.Queryable<ProjectARVRReuslt>().ToList()).Msg);
        var summaries = db.Queryable<ObjectiveTestResultRecord>().ToList();
        if (finalized)
        {
            ObjectiveTestResultRecord summary = Assert.Single(summaries);
            Assert.True(summary.IsFinalized);
            Assert.Equal(oldStep.Msg, summary.Msg);
            Assert.Equal(oldStep.ObjectiveSessionKey, summary.ObjectiveSessionKey);
            Assert.Equal(Newtonsoft.Json.JsonConvert.SerializeObject(oldObjective), ResultJsonPayloadStorage.LoadObjectiveTestResultJson(db, summary.Id));
        }
        else
            Assert.Empty(summaries);
        Assert.Equal(0, incoming.Id);
    }

    private static (MeasureBatchModel Batch, ProjectARVRReuslt Result, ObjectiveTestResult Objective) CreateReplay(string message)
    {
        var batch = new MeasureBatchModel { Id = 17, Code = "engine-batch", Name = "same-product" };
        var objective = ObjectiveTestResult.StartSession(DateTime.Now);
        objective.Msg = message;
        var result = new ProjectARVRReuslt
        {
            BatchId = batch.Id, Code = batch.Code, SN = batch.Name, Model = "inspection", BatchDatabaseKey = "source-a",
            ObjectiveSessionKey = objective.ObjectiveSessionKey, Msg = message,
            ViewResultJson = Newtonsoft.Json.JsonConvert.SerializeObject(new { message }),
        };
        return (batch, result, objective);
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
                new ProjectARVRReuslt { Id = stepId, SN = serial, Model = "measurement" }, new ObjectiveTestResult(), timing: null);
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
