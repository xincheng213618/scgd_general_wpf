namespace ProjectARVRPro.Tests;

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class ArvrSqliteCleanupProviderTests
{
    [Fact]
    public void HistoryCleanupKeepsEarlyStepsOfRetainedBatchesWithoutKeepingExpiredReruns()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        var store = new ResultStatisticsDataStore(database.Path);
        store.InitializeSchema();
        DateTime cutoff = DateTime.Now.AddMonths(-1);
        int early, late, clockAdjusted, legacyLate;
        using (var db = database.CreateClient())
        {
            int expired = InsertStep("repeat", "expired run", -12);
            early = InsertStep("repeat", "early step", -6);
            InsertStep("orphan", "standalone expired step", -5);
            late = InsertStep("repeat", "late step", 6);
            // Even a step under an expired header retains its own recent timestamp's protection.
            clockAdjusted = InsertStep("clock-adjusted", "recently dated step", 5);
            InsertStep("legacy", "legacy early", -5);
            legacyLate = InsertStep("legacy", "legacy late", 5);
            db.Insertable(new[]
            {
                new ObjectiveTestResultRecord { SN = "repeat", ResultId = expired, CreateTime = cutoff.AddDays(-13), UpdateTime = cutoff.AddDays(-10), IsFinalized = true },
                new ObjectiveTestResultRecord { SN = "repeat", ResultId = late, CreateTime = cutoff.AddDays(-7), UpdateTime = cutoff.AddDays(7), IsFinalized = true },
                new ObjectiveTestResultRecord { SN = "clock-adjusted", ResultId = clockAdjusted, CreateTime = cutoff.AddDays(-8), UpdateTime = cutoff.AddDays(-7), IsFinalized = true },
                new ObjectiveTestResultRecord { SN = "legacy", ResultId = 0, CreateTime = cutoff.AddDays(-6), UpdateTime = cutoff.AddDays(6), IsFinalized = true },
            }).ExecuteCommand();

            int InsertStep(string sn, string name, int days) => db.Insertable(new ProjectARVRReuslt
            {
                SN = sn, Model = name, CreateTime = cutoff.AddDays(days), RunTime = 250,
            }).ExecuteReturnIdentity();
        }

        new ArvrSqliteCleanupProvider(database.Path).CleanupHistory(1);

        using var verification = database.CreateClient();
        int[] retainedIds = verification.Queryable<ProjectARVRReuslt>().Select(step => step.Id).ToList().OrderBy(id => id).ToArray();
        Assert.Equal([early, late, clockAdjusted, legacyLate], retainedIds);

        var records = store.QueryRecords(new() { From = cutoff, ToExclusive = cutoff.AddDays(8) });
        Assert.Equal(2, records.Count);
        Assert.Equal([early, late], store.QueryFlowDetails(Assert.Single(records, row => row.SN == "repeat")).Select(step => step.Id));
        Assert.Equal([legacyLate], store.QueryFlowDetails(Assert.Single(records, row => row.SN == "legacy")).Select(step => step.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HistoryCleanupKeepsRetiredBoundariesForExistingAndFutureReruns(bool rerunAlreadyExists)
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        var local = new ResultStatisticsDataStore(database.Path);
        local.InitializeSchema();
        DateTime retainedDay = DateTime.Now.AddMonths(-1).Date.AddDays(7);
        const string leftSn = "BODY_L_120000";
        const string rightSn = "BODY_R_120030";
        int expiredObjectiveId, oldStepId;
        using (var db = database.CreateClient())
        {
            // The step has a recent timestamp, even though its objective batch expired.
            oldStepId = InsertStep(db, leftSn, retainedDay.AddHours(-1), 9_000);
            expiredObjectiveId = InsertBatch(db, leftSn, oldStepId, retainedDay.AddDays(-14));
        }

        int leftStepId = 0, rightStepId = 0, leftObjectiveId = 0;
        if (rerunAlreadyExists) InsertPair();
        var cleanup = new ArvrSqliteCleanupProvider(database.Path);
        cleanup.CleanupHistory(1);
        if (!rerunAlreadyExists) InsertPair();
        cleanup.CleanupHistory(1);

        using (var db = database.CreateClient())
        {
            Assert.True(db.Queryable<ProjectARVRReuslt>().Any(row => row.Id == oldStepId));
            Assert.Equal(2, db.Queryable<ObjectiveTestResultRecord>().Count());
        }
        Assert.Null(local.GetRecord(expiredObjectiveId));

        using (var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig()))
            Assert.Equal(leftStepId, Assert.Single(manager.GetObjectiveTestFlowResults(leftObjectiveId)).Id);

        var offline = new ResultStatisticsDataStore(database.Path, readOnly: true);
        foreach (ResultStatisticsDataStore store in new[] { local, offline })
        {
            var query = new ResultStatisticsQuery { From = retainedDay, ToExclusive = retainedDay.AddDays(1), PageSize = 10 };
            var rows = store.QueryRecords(query);
            Assert.Equal(2, rows.Count);
            Assert.Equal(2, store.QueryRecordCount(query));
            var left = Assert.Single(rows, row => row.SN == leftSn);
            Assert.Equal(1, left.ExecutionIndex);
            Assert.Equal(oldStepId, left.PreviousResultId);
            Assert.Equal(1, left.FlowCount);
            Assert.Equal(1_000, left.FlowRunTimeMilliseconds);
            Assert.Equal(leftStepId, Assert.Single(store.QueryFlowDetailsForExport(left)).Id);

            var pair = Assert.Single(store.QueryCombinedRecords(query).Rows);
            Assert.Equal(2, pair.FlowCount);
            Assert.Equal(3_000, pair.FlowRunTimeMilliseconds);
            Assert.Equal([leftStepId, rightStepId], store.QueryFlowDetails(pair).Select(step => step.Id));
            var single = store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, retainedDay.AddHours(13)).Summary;
            Assert.Equal(2, single.TotalCount);
            Assert.Equal(1_500, single.AverageFlowRunTimeMilliseconds);
            var combined = store.QueryCombinedDashboard(query, ResultStatisticsPeriodMode.Day, retainedDay.AddHours(13)).Summary;
            Assert.Equal(1, combined.TotalCount);
            Assert.Equal(3_000, combined.AverageFlowRunTimeMilliseconds);
        }

        void InsertPair()
        {
            using var db = database.CreateClient();
            DateTime time = retainedDay.AddHours(12);
            leftStepId = InsertStep(db, leftSn, time, 1_000);
            leftObjectiveId = InsertBatch(db, leftSn, leftStepId, time);
            rightStepId = InsertStep(db, rightSn, time.AddSeconds(30), 2_000);
            InsertBatch(db, rightSn, rightStepId, time.AddSeconds(30));
        }

        static int InsertStep(SqlSugar.SqlSugarClient db, string sn, DateTime time, int runtime) => db.Insertable(new ProjectARVRReuslt
        {
            SN = sn, Model = "PG", CreateTime = time, RunTime = runtime,
        }).ExecuteReturnIdentity();

        static int InsertBatch(SqlSugar.SqlSugarClient db, string sn, int stepId, DateTime time) => db.Insertable(new ObjectiveTestResultRecord
        {
            SN = sn, ResultId = stepId, CreateTime = time.AddSeconds(-1), UpdateTime = time, IsFinalized = true, TotalResult = true,
        }).ExecuteReturnIdentity();
    }

    [Fact]
    public void OfflineHistoryUsesRetiredBoundaryWhenAnEarlierSnapshotIncludesTheSameHeader()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        DateTime day = new(2026, 9, 10);
        const string sn = "BODY_L_130000";
        int earlierSnapshotId, firstStepId, finalArchivedStepId, currentStepId;
        using (var db = database.CreateClient())
        {
            firstStepId = InsertStep(1_000);
            finalArchivedStepId = InsertStep(2_000);
            currentStepId = InsertStep(3_000);
            earlierSnapshotId = db.Insertable(new ObjectiveTestResultRecord
            {
                SN = sn, ResultId = firstStepId, CreateTime = day, UpdateTime = day.AddHours(1), IsFinalized = false,
            }).ExecuteReturnIdentity();
            db.Insertable(new ObjectiveTestResultRecord
            {
                SN = sn, ResultId = currentStepId, CreateTime = day.AddHours(2), UpdateTime = day.AddHours(3), IsFinalized = true,
            }).ExecuteCommand();
            db.Ado.ExecuteCommand($$"""
                INSERT INTO "{{ResultFlowBoundaries.TableName}}" ("Id", "SN", "ResultId") VALUES (@id, @sn, @stepId);
                """, new SqlSugar.SugarParameter("@id", earlierSnapshotId), new SqlSugar.SugarParameter("@sn", sn),
                new SqlSugar.SugarParameter("@stepId", finalArchivedStepId));

            int InsertStep(int runtime) => db.Insertable(new ProjectARVRReuslt
            {
                SN = sn, Model = "PG", CreateTime = day, RunTime = runtime,
            }).ExecuteReturnIdentity();
        }

        var offline = new ResultStatisticsDataStore(database.Path, readOnly: true);
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), PageSize = 10 };
        var row = Assert.Single(offline.QueryRecords(query));
        Assert.Equal(firstStepId, offline.GetRecord(earlierSnapshotId)?.ResultId);
        Assert.Equal(1, row.ExecutionIndex);
        Assert.Equal(finalArchivedStepId, row.PreviousResultId);
        Assert.Equal(1, row.FlowCount);
        Assert.Equal(currentStepId, Assert.Single(offline.QueryFlowDetails(row)).Id);
        Assert.Equal(3_000, offline.QueryDashboard(query, ResultStatisticsPeriodMode.Day, day).Summary.AverageFlowRunTimeMilliseconds);
    }

    [Fact]
    public void HistoryCleanupRetainsIdBoundStepsOfLegacyHeadersWithoutCompletionTime()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        DateTime expired = DateTime.Now.AddMonths(-1).AddDays(-7);
        using (var db = database.CreateClient())
        {
            db.Ado.ExecuteCommand("CREATE TABLE ARVRReuslt (Id INTEGER PRIMARY KEY, SN TEXT, CreateTime TEXT);");
            db.Ado.ExecuteCommand("CREATE TABLE ObjectiveTestResultRecord (Id INTEGER PRIMARY KEY, SN TEXT, ResultId INTEGER, CreateTime TEXT, UpdateTime TEXT);");
            db.Ado.ExecuteCommand("INSERT INTO ARVRReuslt VALUES (1,'retained',@expired),(2,'orphan',@expired);", new SqlSugar.SugarParameter("@expired", expired));
            db.Ado.ExecuteCommand("INSERT INTO ObjectiveTestResultRecord VALUES (1,'retained',1,@expired,NULL);", new SqlSugar.SugarParameter("@expired", expired));
        }

        new ArvrSqliteCleanupProvider(database.Path).CleanupHistory(1);

        using var verification = database.CreateClient();
        Assert.Equal(1, Assert.Single(verification.Ado.SqlQuery<int>("SELECT Id FROM ARVRReuslt;")));
        Assert.Equal(1, Assert.Single(verification.Ado.SqlQuery<int>("SELECT Id FROM ObjectiveTestResultRecord;")));
    }

    [Fact]
    public void HistoryCleanupKeepsItsAgeRuleWhenLegacyTablesDoNotHaveOwnershipColumns()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        DateTime cutoff = DateTime.Now.AddMonths(-1);
        using (var db = database.CreateClient())
        {
            db.Ado.ExecuteCommand("CREATE TABLE ARVRReuslt (Id INTEGER PRIMARY KEY, CreateTime TEXT);");
            db.Ado.ExecuteCommand("CREATE TABLE ObjectiveTestResultRecord (Id INTEGER PRIMARY KEY, UpdateTime TEXT);");
            var older = new SqlSugar.SugarParameter("@older", cutoff.AddDays(-7));
            var newer = new SqlSugar.SugarParameter("@newer", cutoff.AddDays(7));
            db.Ado.ExecuteCommand("INSERT INTO ARVRReuslt VALUES (1,@older),(2,@newer);", older, newer);
            db.Ado.ExecuteCommand("INSERT INTO ObjectiveTestResultRecord VALUES (1,@older),(2,@newer);", older, newer);
        }

        new ArvrSqliteCleanupProvider(database.Path).CleanupHistory(1);

        using var verification = database.CreateClient();
        Assert.Equal(2, Assert.Single(verification.Ado.SqlQuery<int>("SELECT Id FROM ARVRReuslt;")));
        Assert.Equal(2, Assert.Single(verification.Ado.SqlQuery<int>("SELECT Id FROM ObjectiveTestResultRecord;")));
    }

    [Fact]
    public void FullCleanupDoesNotGiveDeletedHistoryIdsToNewResults()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        var store = new ResultStatisticsDataStore(database.Path);
        store.InitializeSchema();
        const string oldJson = "{\"reading\":1}";
        const string newJson = "{\"reading\":2}";
        var selectedResult = new ProjectARVRReuslt { SN = "first measurement" };
        int selectedObjectiveId;
        using (var db = database.CreateClient())
        {
            selectedResult.Id = db.Insertable(selectedResult).ExecuteReturnIdentity();
            selectedObjectiveId = db.Insertable(new ObjectiveTestResultRecord { ResultId = selectedResult.Id }).ExecuteReturnIdentity();
            db.Ado.ExecuteCommand($"INSERT INTO \"{ResultFlowBoundaries.TableName}\" (\"Id\", \"SN\", \"ResultId\") VALUES (1, 'retired', 1);");
            ResultJsonPayloadStorage.SaveViewResultJson(db, selectedResult.Id, oldJson);
            ResultJsonPayloadStorage.SaveObjectiveTestResultJson(db, selectedObjectiveId, oldJson);
        }

        new ArvrSqliteCleanupProvider(database.Path).CleanupAll();

        var nextResult = new ProjectARVRReuslt { SN = "second measurement" };
        int nextObjectiveId;
        using (var db = database.CreateClient())
        {
            Assert.Equal(0, db.Queryable<ProjectARVRReuslt>().Count());
            Assert.Equal(0, db.Queryable<ObjectiveTestResultRecord>().Count());
            Assert.Equal(0, db.Ado.GetInt($"SELECT COUNT(*) FROM \"{ResultFlowBoundaries.TableName}\";"));
            nextResult.Id = db.Insertable(nextResult).ExecuteReturnIdentity();
            nextObjectiveId = db.Insertable(new ObjectiveTestResultRecord { ResultId = nextResult.Id }).ExecuteReturnIdentity();
            ResultJsonPayloadStorage.SaveViewResultJson(db, nextResult.Id, newJson);
            ResultJsonPayloadStorage.SaveObjectiveTestResultJson(db, nextObjectiveId, newJson);
        }

        Assert.True(nextResult.Id > selectedResult.Id);
        Assert.True(nextObjectiveId > selectedObjectiveId);
        Assert.Equal(string.Empty, store.LoadViewResultJson(selectedResult));
        Assert.Null(store.GetRecord(selectedObjectiveId));
        Assert.Equal(newJson, store.LoadViewResultJson(nextResult));
        Assert.Equal(newJson, store.GetRecord(nextObjectiveId)?.ObjectiveTestResultJson);

        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        selectedResult.ViewResultJson = oldJson;
        var timing = new ResultSqliteWriteTiming();
        manager.Save(selectedResult, timing);
        Assert.False(timing.Succeeded);
        Assert.Null(timing.PayloadMs);
        Assert.Null(timing.PublicationMs);
        Assert.Equal(nextResult.Id, Assert.Single(manager.ViewResluts).Id);

        var delayedImage = new ResultImageExportPathUpdate(true, "old-result.png", false, null);
        var failure = Assert.Throws<InvalidOperationException>(() => manager.UpdateSavedImagePaths(selectedResult, delayedImage));
        Assert.Contains("affectedRows=0", failure.Message);
        Assert.Null(selectedResult.SavedResultImageFileName);
        using var verification = database.CreateClient();
        Assert.Null(Assert.Single(verification.Queryable<ProjectARVRReuslt>().ToList()).SavedResultImageFileName);
        Assert.Equal(newJson, ResultJsonPayloadStorage.LoadViewResultJson(verification, nextResult.Id));
    }
}
