namespace ProjectARVRPro.Tests;

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class ArvrSqliteCleanupProviderTests
{
    [Fact]
    public void HistoryCleanupRetainsOldStepsOnlyForTheirKeyedOrLegacyOwner()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        var store = new ResultStatisticsDataStore(database.Path);
        store.InitializeSchema();
        DateTime cutoff = DateTime.Now.AddMonths(-1);
        const string serial = "same-serial";
        int keyedEarly, legacyEarly, legacyEnd, recentOrphan, expiredLegacyObjective;
        using (var db = database.CreateClient())
        {
            int expiredLegacy = Step(serial, null, -12);
            expiredLegacyObjective = Objective(serial, null, expiredLegacy, -11);
            int expiredKeyed = Step(serial, "expired", -10);
            Objective(serial, "expired", expiredKeyed, -9);
            keyedEarly = Step(serial, "retained", -8);
            Step("different-serial", "retained", -7);
            Step(serial, "orphan", -6);
            legacyEarly = Step(serial, null, -5);
            legacyEnd = Step(serial, null, 1);
            recentOrphan = Step(serial, "orphan", 2);
            Objective(serial, "retained", 0, 1); // a stored step can outlive a failed summary endpoint update
            Objective(serial, null, legacyEnd, 2);

            int Step(string sn, string? key, int day) => db.Insertable(new ProjectARVRReuslt
            {
                SN = sn, ObjectiveSessionKey = key, CreateTime = cutoff.AddDays(day), Model = "synthetic",
            }).ExecuteReturnIdentity();

            int Objective(string sn, string? key, int resultId, int day) => db.Insertable(new ObjectiveTestResultRecord
            {
                SN = sn, ObjectiveSessionKey = key, ResultId = resultId, CreateTime = cutoff.AddDays(day - 2),
                UpdateTime = cutoff.AddDays(day), IsFinalized = true,
            }).ExecuteReturnIdentity();
        }

        new ArvrSqliteCleanupProvider(database.Path).CleanupHistory(1);

        using var verification = database.CreateClient();
        Assert.Equal([keyedEarly, legacyEarly, legacyEnd, recentOrphan], verification.Queryable<ProjectARVRReuslt>()
            .OrderBy(row => row.Id).Select(row => row.Id).ToArray());
        Assert.Equal(expiredLegacyObjective, Assert.Single(verification.Ado.SqlQuery<int>($"SELECT Id FROM {ResultFlowBoundaries.TableName}")));
    }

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

        var records = store.QueryRecordPage(new() { From = cutoff, ToExclusive = cutoff.AddDays(8) }).Rows;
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
            var rows = store.QueryRecordPage(query).Rows;
            Assert.Equal(2, rows.Count);
            Assert.Equal(2, store.QueryRecordPage(query).TotalCount);
            var left = Assert.Single(rows, row => row.SN == leftSn);
            Assert.Equal(1, left.ExecutionIndex);
            Assert.Equal(oldStepId, left.PreviousResultId);
            Assert.Equal(1, left.FlowCount);
            Assert.Equal(1_000, left.FlowRunTimeMilliseconds);
            Assert.Equal(leftStepId, Assert.Single(store.QueryFlowDetailsForExport(left)).Id);

            var pair = Assert.Single(store.QueryCombinedRecords(query).Rows);
            Assert.Equal(2, pair.FlowCount);
            Assert.Equal(3_000, pair.FlowRunTimeMilliseconds);
            Assert.Equal(leftStepId, Assert.Single(store.QueryFlowDetails(pair.Left)).Id);
            Assert.Equal(rightStepId, Assert.Single(store.QueryFlowDetails(pair.Right)).Id);
            var single = store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, retainedDay.AddHours(13), includeTrend: true).Summary;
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
        var row = Assert.Single(offline.QueryRecordPage(query).Rows);
        Assert.Equal(firstStepId, offline.GetRecord(earlierSnapshotId)?.ResultId);
        Assert.Equal(1, row.ExecutionIndex);
        Assert.Equal(finalArchivedStepId, row.PreviousResultId);
        Assert.Equal(1, row.FlowCount);
        Assert.Equal(currentStepId, Assert.Single(offline.QueryFlowDetails(row)).Id);
        Assert.Equal(3_000, offline.QueryDashboard(query, ResultStatisticsPeriodMode.Day, day, includeTrend: true).Summary.AverageFlowRunTimeMilliseconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownPredecessorCannotEraseKnownOwnershipDuringCleanupOrHistory(bool archiveUnknown)
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        var local = new ResultStatisticsDataStore(database.Path);
        local.InitializeSchema();
        DateTime cutoff = DateTime.Now.AddMonths(-1);
        const string sn = "same serial";
        int expiredStep, recentOldStep, currentEarlyStep, currentStep, currentObjectiveId;
        using (var db = database.CreateClient())
        {
            expiredStep = InsertStep(-11, 7_000);
            recentOldStep = InsertStep(5, 8_000);
            currentEarlyStep = InsertStep(-6, 1_000);
            currentStep = InsertStep(8, 2_000);
            InsertBatch(recentOldStep, -7);
            int unknownId = InsertBatch(0, 6);
            currentObjectiveId = InsertBatch(currentStep, 9);
            if (archiveUnknown)
            {
                // A historical snapshot can carry a SQL NULL in the optional archived endpoint.
                db.Ado.ExecuteCommand($$"""
                    INSERT INTO "{{ResultFlowBoundaries.TableName}}" ("Id", "SN", "ResultId")
                    SELECT "Id", "SN", NULL FROM "ObjectiveTestResultRecord" WHERE "Id" = @id;
                    DELETE FROM "ObjectiveTestResultRecord" WHERE "Id" = @id;
                    """, new SqlSugar.SugarParameter("@id", unknownId));
            }

            int InsertStep(int days, int runtime) => db.Insertable(new ProjectARVRReuslt
            {
                SN = sn, Model = "PG", CreateTime = cutoff.AddDays(days), RunTime = runtime,
            }).ExecuteReturnIdentity();

            int InsertBatch(int resultId, int day) => db.Insertable(new ObjectiveTestResultRecord
            {
                SN = sn, ResultId = resultId, CreateTime = cutoff.AddDays(day).AddHours(-1),
                UpdateTime = cutoff.AddDays(day), IsFinalized = true, TotalResult = true,
            }).ExecuteReturnIdentity();
        }

        new ArvrSqliteCleanupProvider(database.Path).CleanupHistory(1);

        using (var db = database.CreateClient())
        {
            Assert.False(db.Queryable<ProjectARVRReuslt>().Any(row => row.Id == expiredStep));
            Assert.True(db.Queryable<ProjectARVRReuslt>().Any(row => row.Id == recentOldStep));
        }
        using (var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig()))
            Assert.Equal([currentEarlyStep, currentStep], manager.GetObjectiveTestFlowResults(currentObjectiveId).Select(step => step.Id));

        var query = new ResultStatisticsQuery { From = cutoff.AddDays(8), ToExclusive = cutoff.AddDays(10) };
        foreach (var store in new[] { local, new ResultStatisticsDataStore(database.Path, readOnly: true) })
        {
            var row = Assert.Single(store.QueryRecordPage(query).Rows);
            Assert.Equal(recentOldStep, row.PreviousResultId);
            Assert.Equal(2, row.FlowCount);
            Assert.Equal([currentEarlyStep, currentStep], store.QueryFlowDetails(row).Select(step => step.Id));
            Assert.Equal(3_000, store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, cutoff.AddDays(10), includeTrend: true).Summary.AverageFlowRunTimeMilliseconds);
        }
    }

    [Fact]
    public void OldOfflineDatabaseSkipsNullPredecessorWithoutChangingItsTimeFallback()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        using (var db = database.CreateClient())
        {
            db.Ado.ExecuteCommand("""
                CREATE TABLE ARVRReuslt (Id INTEGER PRIMARY KEY, SN TEXT, BatchId INTEGER, Model TEXT, CreateTime TEXT, RunTime INTEGER);
                CREATE TABLE ObjectiveTestResultRecord (Id INTEGER PRIMARY KEY, SN TEXT, ResultId INTEGER, BatchId INTEGER,
                    CreateTime TEXT, UpdateTime TEXT, TotalResult INTEGER);
                INSERT INTO ARVRReuslt VALUES (1,'same',1,'old','2026-09-10 12:00:00',1000),
                    (2,'same',2,'current','2026-09-11 12:00:00',2000), (3,'legacy',3,'timed','2026-09-11 12:00:00',3000);
                INSERT INTO ObjectiveTestResultRecord VALUES (1,'same',1,1,'2026-09-10 11:00:00','2026-09-10 12:00:00',1),
                    (2,'same',NULL,2,'2026-09-10 13:00:00','2026-09-10 14:00:00',0),
                    (3,'same',2,3,'2026-09-11 11:00:00','2026-09-11 12:00:00',1),
                    (4,'legacy',NULL,4,'2026-09-11 11:00:00','2026-09-11 12:00:00',1);
                """);
        }

        var store = new ResultStatisticsDataStore(database.Path, readOnly: true);
        var query = new ResultStatisticsQuery { From = new DateTime(2026, 9, 10), ToExclusive = new DateTime(2026, 9, 12) };
        var records = store.QueryRecordPage(query).Rows;
        var latest = Assert.Single(records, row => row.Id == 3);
        var legacy = Assert.Single(records, row => row.Id == 4);
        Assert.Equal(1, latest.PreviousResultId);
        Assert.Equal(2, Assert.Single(store.QueryFlowDetails(latest)).Id);
        Assert.Equal(3, Assert.Single(store.QueryFlowDetails(legacy)).Id);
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
            ResultJsonPayloadStorage.SaveViewResultPayload(db, selectedResult.Id, ResultJsonPayloadStorage.Compress(oldJson));
            ResultJsonPayloadStorage.SaveObjectiveTestResultPayload(db, selectedObjectiveId, ResultJsonPayloadStorage.Compress(oldJson));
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
            ResultJsonPayloadStorage.SaveViewResultPayload(db, nextResult.Id, ResultJsonPayloadStorage.Compress(newJson));
            ResultJsonPayloadStorage.SaveObjectiveTestResultPayload(db, nextObjectiveId, ResultJsonPayloadStorage.Compress(newJson));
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
