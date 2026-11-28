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

        RunHistoryCleanup(database.Path);

        using var verification = database.CreateClient();
        int[] retainedIds = verification.Queryable<ProjectARVRReuslt>().Select(step => step.Id).ToList().OrderBy(id => id).ToArray();
        Assert.Equal([early, late, clockAdjusted, legacyLate], retainedIds);

        var records = store.QueryRecords(new() { From = cutoff, ToExclusive = cutoff.AddDays(8) });
        Assert.Equal(2, records.Count);
        Assert.Equal([early, late], store.QueryFlowDetails(Assert.Single(records, row => row.SN == "repeat")).Select(step => step.Id));
        Assert.Equal([legacyLate], store.QueryFlowDetails(Assert.Single(records, row => row.SN == "legacy")).Select(step => step.Id));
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

        RunHistoryCleanup(database.Path);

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

        RunHistoryCleanup(database.Path);

        using var verification = database.CreateClient();
        Assert.Equal(2, Assert.Single(verification.Ado.SqlQuery<int>("SELECT Id FROM ARVRReuslt;")));
        Assert.Equal(2, Assert.Single(verification.Ado.SqlQuery<int>("SELECT Id FROM ObjectiveTestResultRecord;")));
    }

    private static void RunHistoryCleanup(string path)
    {
        string originalPath = ViewResultManager.SqliteDbPath;
        try
        {
            ViewResultManager.SqliteDbPath = path;
            new ArvrSqliteCleanupProvider().CleanupHistory(1);
        }
        finally { ViewResultManager.SqliteDbPath = originalPath; }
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
            ResultJsonPayloadStorage.SaveViewResultJson(db, selectedResult.Id, oldJson);
            ResultJsonPayloadStorage.SaveObjectiveTestResultJson(db, selectedObjectiveId, oldJson);
        }

        string originalPath = ViewResultManager.SqliteDbPath;
        try
        {
            ViewResultManager.SqliteDbPath = database.Path;
            new ArvrSqliteCleanupProvider().CleanupAll();
        }
        finally { ViewResultManager.SqliteDbPath = originalPath; }

        var nextResult = new ProjectARVRReuslt { SN = "second measurement" };
        int nextObjectiveId;
        using (var db = database.CreateClient())
        {
            Assert.Equal(0, db.Queryable<ProjectARVRReuslt>().Count());
            Assert.Equal(0, db.Queryable<ObjectiveTestResultRecord>().Count());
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
