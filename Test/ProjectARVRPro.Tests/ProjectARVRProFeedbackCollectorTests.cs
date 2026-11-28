using ColorVision.UI.Desktop.Feedback;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class ProjectARVRProFeedbackCollectorTests
{
    [Fact]
    public void ConfigurationSnapshotUsesProjectDirectoryAndIncludesOldCurrentConfigOnly()
    {
        string directory = Directory.CreateTempSubdirectory("ColorVision-ARVRConfigFeedback-").FullName;
        string originalDirectory = ViewResultManager.DirectoryPath;
        var files = new List<(string EntryPath, string FilePath)>();
        try
        {
            ViewResultManager.DirectoryPath = directory;
            string configPath = Path.Combine(directory, "ProjectARVRProProcessGroups.json");
            const string json = """
                {"ActiveGroupIndex":0,"Groups":[{"PictureSwitchConfig":{"SuccessDelayMs":500},"ConfigJson":"{\"ExposureTimeMs\":50,\"ApiKey\":\"project-secret\"}"}],"RecipeConfig":{"Lv":123.4}}
                """;
            File.WriteAllText(configPath, json);
            File.SetLastWriteTimeUtc(configPath, DateTime.UtcNow.AddYears(-1));
            File.WriteAllText(Path.Combine(directory, "ProcessGroups.json"), "legacy file must not be collected");
            var collector = new ProjectARVRProConfigurationFeedbackCollector();
            Assert.True(new CollectorItem(collector).IsChecked);
            Assert.False((ColorVision.UI.IFeedbackLogCollector)collector is ColorVision.UI.IFeedbackLogTimeRangeCollector);
            files = collector.CollectFiles().ToList();
            var file = Assert.Single(files);
            Assert.Equal("Config/ProjectARVRProProcessGroups.json", file.EntryPath);
            JObject snapshot = JObject.Parse(File.ReadAllText(file.FilePath));
            Assert.Equal(500, snapshot["Groups"]![0]!["PictureSwitchConfig"]!.Value<int>("SuccessDelayMs"));
            JObject nested = JObject.Parse(snapshot["Groups"]![0]!.Value<string>("ConfigJson")!);
            Assert.Equal(50, nested.Value<int>("ExposureTimeMs"));
            Assert.Equal("[REDACTED]", nested.Value<string>("ApiKey"));
            Assert.Equal(123.4, snapshot["RecipeConfig"]!.Value<double>("Lv"));
            Assert.Equal(json, File.ReadAllText(configPath));
        }
        finally
        {
            ViewResultManager.DirectoryPath = originalDirectory;
            foreach (var file in files) File.Delete(file.FilePath);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FeedbackExportsRecentPhasesLinkedGroupAndFullPayloadsFromActualSchema(bool withArchivedBoundaries)
    {
        string directory = Directory.CreateTempSubdirectory("ColorVision-ARVRFeedback-").FullName;
        string sourcePath = Path.Combine(directory, "ProjectARVRPro.db");
        string originalPath = ViewResultManager.SqliteDbPath;
        var files = new List<(string EntryPath, string FilePath)>();
        try
        {
            DateTime old = DateTime.Now.AddDays(-10);
            DateTime recent = DateTime.Now.AddHours(-1);
            int recentId;
            int linkedId;
            int groupId;
            int archivedGroupId = 0;
            int archivedStepId = 0;
            const string resultJson = "{\"Lv\":123.4,\"Bv\":12.3,\"note\":\"取图耗时分析\"}";
            const string groupJson = "{\"TotalResult\":true}";
            using (var db = CreateDb(sourcePath))
            {
                db.CodeFirst.InitTables<ProjectARVRReuslt, ObjectiveTestResultRecord>();
                ResultJsonPayloadStorage.EnsureSchema(db);
                if (withArchivedBoundaries)
                {
                    archivedStepId = db.Insertable(new ProjectARVRReuslt { SN = "feedback", CreateTime = recent.AddHours(-1) }).ExecuteReturnIdentity();
                    archivedGroupId = db.Insertable(new ObjectiveTestResultRecord
                    {
                        ResultId = archivedStepId, SN = " feedback ", CreateTime = old, UpdateTime = old,
                    }).ExecuteReturnIdentity();
                    db.Deleteable<ObjectiveTestResultRecord>().Where(row => row.Id == archivedGroupId).ExecuteCommand();
                }
                var result = new ProjectARVRReuslt
                {
                    BatchId = 81, SN = "feedback", CreateTime = old, FlowStartedAt = recent,
                    FlowCompletedAt = recent.AddSeconds(18), RunTime = 18000,
                    PictureSwitchStartedAt = recent.AddSeconds(-2), PictureSwitchCompletedAt = recent.AddSeconds(-1),
                };
                recentId = db.Insertable(result).ExecuteReturnIdentity();
                ResultJsonPayloadStorage.SaveViewResultJson(db, recentId, resultJson);
                linkedId = db.Insertable(new ProjectARVRReuslt { SN = "linked", CreateTime = old }).ExecuteReturnIdentity();
                db.Insertable(new ProjectARVRReuslt { SN = "unrelated old", CreateTime = old }).ExecuteCommand();
                groupId = db.Insertable(new ObjectiveTestResultRecord
                {
                    ResultId = recentId, SN = "feedback", CreateTime = old, UpdateTime = old
                }).ExecuteReturnIdentity();
                ResultJsonPayloadStorage.SaveObjectiveTestResultJson(db, groupId, groupJson);
                db.Insertable(new ObjectiveTestResultRecord { ResultId = linkedId, CreateTime = old, UpdateTime = recent }).ExecuteCommand();
                db.Insertable(new ObjectiveTestResultRecord { CreateTime = old, UpdateTime = old }).ExecuteCommand();
                if (withArchivedBoundaries)
                {
                    db.Ado.ExecuteCommand("""
                        CREATE TABLE ObjectiveResultFlowBoundary(Id INTEGER PRIMARY KEY, SN TEXT, ResultId INTEGER);
                        INSERT INTO ObjectiveResultFlowBoundary VALUES (@groupId, ' feedback ', @stepId), (11, 'linked', 11), (12, 'unrelated old', 12);
                        """, new SugarParameter("@groupId", archivedGroupId), new SugarParameter("@stepId", archivedStepId));
                }
            }

            ViewResultManager.SqliteDbPath = sourcePath;
            var collector = new ProjectARVRProFeedbackCollector();
            var item = new CollectorItem(collector);
            Assert.True(item.IsChecked);
            Assert.Equal(7, item.SelectedDays);
            Assert.Equal(directory, collector.LogDirectory);
            files = collector.CollectFiles().ToList();
            string target = Assert.Single(files, file => file.EntryPath == "Database/ProjectARVRPro.db").FilePath;
            using (var result = CreateDb(target))
            {
                int[] expectedStepIds = withArchivedBoundaries ? [archivedStepId, recentId, linkedId] : [recentId, linkedId];
                Assert.Equal(expectedStepIds, result.Queryable<ProjectARVRReuslt>().OrderBy(row => row.Id).Select(row => row.Id).ToArray());
                Assert.Equal(2, result.Queryable<ObjectiveTestResultRecord>().Count());
                ProjectARVRReuslt row = result.Queryable<ProjectARVRReuslt>().InSingle(recentId);
                Assert.Equal(18000, row.RunTime);
                Assert.Equal(18, (row.FlowCompletedAt!.Value - row.FlowStartedAt!.Value).TotalSeconds);
                Assert.Equal(resultJson, ResultJsonPayloadStorage.LoadViewResultJson(result, recentId));
                Assert.Equal(groupJson, ResultJsonPayloadStorage.LoadObjectiveTestResultJson(result, groupId));
                Assert.Equal(withArchivedBoundaries, result.DbMaintenance.IsAnyTable("ObjectiveResultFlowBoundary", isCache: false));
                if (withArchivedBoundaries)
                {
                    Assert.Equal(new[] { archivedGroupId, 11 }, result.Ado.SqlQuery<int>("SELECT Id FROM ObjectiveResultFlowBoundary ORDER BY Id"));
                    var exported = new ResultStatisticsDataStore(target, readOnly: true);
                    var rows = exported.QueryRecords(new ResultStatisticsQuery { From = old.Date, ToExclusive = recent.Date.AddDays(1), PageSize = 10 });
                    var group = Assert.Single(rows, row => row.Id == groupId);
                    Assert.Equal(archivedStepId, group.PreviousResultId);
                    Assert.Equal(recentId, Assert.Single(exported.QueryFlowDetailsForExport(group)).Id);
                }
            }
            JObject status = JObject.Parse(File.ReadAllText(files.Single(file => file.EntryPath.EndsWith(".json")).FilePath));
            Assert.Equal("ok", status.Value<string>("Status"));
            using var source = CreateDb(sourcePath);
            Assert.Equal(withArchivedBoundaries ? 4 : 3, source.Queryable<ProjectARVRReuslt>().Count());
            Assert.Equal(3, source.Queryable<ObjectiveTestResultRecord>().Count());
        }
        finally
        {
            ViewResultManager.SqliteDbPath = originalPath;
            SqliteConnection.ClearAllPools();
            foreach (var file in files) File.Delete(file.FilePath);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FeedbackIncludesEarlyOwnedStepsOfBatchCrossingStartWithLiveOrRetiredPredecessor(bool archivePredecessor)
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        string originalPath = ViewResultManager.SqliteDbPath;
        var files = new List<(string EntryPath, string FilePath)>();
        DateTime cutoff = DateTime.Now.AddDays(-7);
        const string sn = "same serial";
        const string earlyJson = "{\"operator\":\"synthetic\",\"step\":1}";
        int earlyId, lateId, groupId, legacyRecentId;
        try
        {
            using (var db = database.CreateClient())
            {
                db.CodeFirst.InitTables<ProjectARVRReuslt, ObjectiveTestResultRecord>();
                ResultJsonPayloadStorage.EnsureSchema(db);
                // A prior same-SN step with a shifted clock still belongs to its original ID range.
                int predecessorStepId = InsertStep(sn, cutoff.AddMinutes(-150));
                int predecessorId = InsertBatch(" same serial ", predecessorStepId, cutoff.AddHours(-6), cutoff.AddHours(-4));
                if (archivePredecessor)
                {
                    ResultFlowBoundaries.EnsureCreated(db);
                    ResultFlowBoundaries.PreserveExpired(db, cutoff);
                    db.Deleteable<ObjectiveTestResultRecord>().Where(row => row.Id == predecessorId).ExecuteCommand();
                }

                InsertStep(sn, cutoff.AddHours(-4));
                InsertStep("other serial", cutoff.AddHours(-2));
                earlyId = InsertStep(sn, cutoff.AddHours(-2));
                ResultJsonPayloadStorage.SaveViewResultJson(db, earlyId, earlyJson);
                InsertStep(sn, DateTime.Now.AddDays(1));
                lateId = InsertStep(sn, cutoff.AddHours(1));
                groupId = InsertBatch(sn, lateId, cutoff.AddHours(-3), cutoff.AddHours(2));
                InsertStep(sn, cutoff.AddHours(-2));
                InsertStep("legacy", cutoff.AddHours(-2));
                legacyRecentId = InsertStep("legacy", cutoff.AddHours(1));
                InsertBatch("legacy", 0, cutoff.AddHours(-3), cutoff.AddHours(2));

                int InsertStep(string serial, DateTime time) => db.Insertable(new ProjectARVRReuslt
                {
                    SN = serial, CreateTime = time, FlowStartedAt = time, FlowCompletedAt = time.AddSeconds(1),
                    Model = "PG", RunTime = 1_000,
                }).ExecuteReturnIdentity();

                int InsertBatch(string serial, int resultId, DateTime start, DateTime end) => db.Insertable(new ObjectiveTestResultRecord
                {
                    SN = serial, ResultId = resultId, CreateTime = start, UpdateTime = end, IsFinalized = true,
                }).ExecuteReturnIdentity();
            }

            ViewResultManager.SqliteDbPath = database.Path;
            files = new ProjectARVRProFeedbackCollector().CollectFiles().ToList();
            string target = Assert.Single(files, file => file.EntryPath == "Database/ProjectARVRPro.db").FilePath;
            using (var exported = CreateDb(target))
            {
                Assert.Equal([earlyId, lateId, legacyRecentId], exported.Queryable<ProjectARVRReuslt>()
                    .OrderBy(row => row.Id).Select(row => row.Id).ToArray());
                Assert.Equal(earlyJson, ResultJsonPayloadStorage.LoadViewResultJson(exported, earlyId));
                Assert.Equal(2, exported.Queryable<ObjectiveTestResultRecord>().Count());
            }

            var offline = new ResultStatisticsDataStore(target, readOnly: true);
            var rows = offline.QueryRecords(new ResultStatisticsQuery { From = cutoff, ToExclusive = cutoff.AddDays(1), PageSize = 10 });
            var batch = Assert.Single(rows, row => row.Id == groupId);
            Assert.Equal([earlyId, lateId], offline.QueryFlowDetailsForExport(batch).Select(row => row.Id));
            Assert.Equal(legacyRecentId, Assert.Single(offline.QueryFlowDetails(Assert.Single(rows, row => row.SN == "legacy"))).Id);
        }
        finally
        {
            ViewResultManager.SqliteDbPath = originalPath;
            foreach (var file in files) File.Delete(file.FilePath);
        }
    }

    private static SqlSugarClient CreateDb(string path) => new(new ConnectionConfig
    {
        ConnectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString(),
        DbType = DbType.Sqlite,
        IsAutoCloseConnection = true,
    });
}
