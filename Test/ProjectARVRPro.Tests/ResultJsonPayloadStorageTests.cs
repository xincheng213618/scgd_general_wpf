using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.MTF.MTFHV048;
using ProjectARVRPro.Process.MTF.MTFHV058;
using SqlSugar;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ProjectARVRPro.Tests;

public sealed class ResultJsonPayloadStorageTests
{
    [Fact]
    public void TimedOutAttemptDoesNotPassWhileItsSuccessfulRetryCanPassTheBatch()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        var objective = ObjectiveTestResult.StartSession(DateTime.Now.AddMinutes(-1));
        ProjectARVRReuslt timedOut = OwnedStep(objective, "inspection");
        timedOut.MarkTimedOutAttempt("synthetic timeout");
        manager.Save(timedOut);
        int objectiveId = manager.SaveObjectiveTestResult(0, timedOut, objective, timing: null);

        ProjectARVRReuslt saved = db.Queryable<ProjectARVRReuslt>().InSingle(timedOut.Id);
        Assert.Equal(FlowStatus.OverTime, saved.FlowStatus);
        Assert.Equal("synthetic timeout", saved.Msg);
        Assert.False(saved.Result);
        ObjectiveTestResultRecord interim = db.Queryable<ObjectiveTestResultRecord>().InSingle(objectiveId);
        Assert.False(interim.LastResult);
        Assert.True(interim.TotalResult);
        Assert.False(interim.IsFinalized);

        ProjectARVRReuslt retry = OwnedStep(objective, timedOut.Model);
        retry.FlowStatus = FlowStatus.Completed;
        manager.Save(retry);
        objective.TotalResult &= retry.Result;
        Assert.Equal(objectiveId, manager.SaveObjectiveTestResult(objectiveId, retry, objective, timing: null));
        ObjectiveTestResultRecord terminal = ObjectiveTestResultRecord.Create(retry, objective);
        terminal.Id = objectiveId;
        Assert.Equal(1, manager.FinalizeObjectiveTestResult(terminal, DateTime.Now));

        IReadOnlyList<ProjectARVRReuslt> attempts = manager.GetObjectiveTestFlowResults(objectiveId);
        Assert.Collection(attempts, first => Assert.False(first.Result), second => Assert.True(second.Result));
        ObjectiveTestResultRecord final = db.Queryable<ObjectiveTestResultRecord>().InSingle(objectiveId);
        Assert.Equal(retry.Id, final.ResultId);
        Assert.True(final.IsFinalized);
        Assert.True(final.TotalResult);
    }

    [Fact]
    public void PreparedPayloadKeepsMetadataUpdatesAndRollbackAtomic()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        const string json = """{"status":"saved"}""";
        var item = new ProjectARVRReuslt { SN = "batch", Model = "original", ViewResultJson = json };
        manager.Save(item);

        item.ViewResultJson = null;
        item.Model = "updated";
        manager.Save(item);
        Assert.Equal(json, ResultJsonPayloadStorage.LoadViewResultJson(db, item.Id));

        int summaryId = manager.SaveObjectiveTestResult(0, item, new ObjectiveTestResult { Msg = "original" }, timing: null);
        string? summary = ResultJsonPayloadStorage.LoadObjectiveTestResultJson(db, summaryId);
        db.Ado.ExecuteCommand("""
            CREATE TRIGGER reject_view BEFORE UPDATE OF "ViewResultJsonGzip" ON "ARVRReuslt"
            WHEN NEW."Model" = 'rejected'
            BEGIN SELECT RAISE(ABORT, 'view payload rejected'); END;
            """);
        db.Ado.ExecuteCommand("""
            CREATE TRIGGER reject_summary BEFORE UPDATE OF "ObjectiveTestResultJsonGzip" ON "ObjectiveTestResultRecord"
            WHEN NEW."LastModel" = 'rejected'
            BEGIN SELECT RAISE(ABORT, 'summary payload rejected'); END;
            """);

        var rejected = new ProjectARVRReuslt { SN = item.SN, Model = "rejected", ViewResultJson = json };
        Assert.Contains("view payload rejected", Assert.ThrowsAny<Exception>(() => manager.Save(rejected)).Message);
        Assert.Equal(0, rejected.Id);
        Assert.Equal(item.Id, Assert.Single(db.Queryable<ProjectARVRReuslt>().ToList()).Id);
        Assert.Same(item, Assert.Single(manager.ViewResluts));

        rejected.Id = item.Id;
        Assert.Contains("summary payload rejected", Assert.ThrowsAny<Exception>(
            () => manager.SaveObjectiveTestResult(summaryId, rejected, new ObjectiveTestResult { Msg = "rejected" }, timing: null)).Message);
        Assert.Equal("updated", Assert.Single(db.Queryable<ObjectiveTestResultRecord>().ToList()).LastModel);
        Assert.Equal(summary, ResultJsonPayloadStorage.LoadObjectiveTestResultJson(db, summaryId));

        item.ViewResultJson = string.Empty;
        manager.Save(item);
        Assert.Null(ResultJsonPayloadStorage.LoadViewResultJson(db, item.Id));
    }

    [Theory]
    [InlineData("{\"status\":\"pending\"}")]
    [InlineData("")]
    public void IgnoredFlowPayloadWriteRollsBackNewHistoryAndCanRetry(string json)
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        db.Ado.ExecuteCommand("""
            CREATE TRIGGER skip_view_payload BEFORE UPDATE OF "ViewResultJsonGzip" ON "ARVRReuslt"
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        var item = new ProjectARVRReuslt { SN = "ignored payload", Model = "step", ViewResultJson = json };

        var error = Assert.Throws<InvalidOperationException>(() => manager.Save(item));

        Assert.Contains(ResultJsonPayloadStorage.ViewResultColumnName, error.Message, StringComparison.Ordinal);
        Assert.Equal(0, item.Id);
        Assert.Empty(manager.ViewResluts);
        Assert.False(db.Queryable<ProjectARVRReuslt>().Any());

        db.Ado.ExecuteCommand("DROP TRIGGER skip_view_payload;");
        manager.Save(item);
        Assert.Same(item, Assert.Single(manager.ViewResluts));
        Assert.Equal(json.Length == 0 ? null : json, ResultJsonPayloadStorage.LoadViewResultJson(db, item.Id));
    }

    [Fact]
    public void FinalizingBatchStoresLatestSnapshotWithCompletionAndPreservesOriginalStart()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        DateTime startedAt = DateTime.Now.Date.AddDays(-1).AddHours(10);
        DateTime completedAt = startedAt.AddMinutes(2);
        var first = new ProjectARVRReuslt { SN = "same serial", Model = "first", CreateTime = startedAt.AddSeconds(20) };
        var last = new ProjectARVRReuslt { SN = first.SN, Model = "last", Result = false, CreateTime = startedAt.AddMinutes(1) };
        manager.Save(first);
        int objectiveId = manager.SaveObjectiveTestResult(0, first, new ObjectiveTestResult { SessionStartTime = startedAt }, timing: null);
        manager.Save(last);

        var snapshot = ObjectiveTestResultRecord.Create(last, new ObjectiveTestResult
        {
            SessionStartTime = startedAt.AddMinutes(1), TotalResult = false, Msg = "current failure",
        });
        snapshot.Id = objectiveId;
        Assert.Equal(1, manager.FinalizeObjectiveTestResult(snapshot, completedAt));

        ObjectiveTestResultRecord stored = Assert.IsType<ObjectiveTestResultRecord>(manager.StatisticsStore.GetRecord(objectiveId));
        Assert.True(stored.IsFinalized);
        Assert.False(stored.TotalResult);
        Assert.Equal(last.Id, stored.ResultId);
        Assert.Equal("last", stored.LastModel);
        Assert.Equal("current failure", stored.Msg);
        Assert.Equal(startedAt, stored.CreateTime);
        Assert.Equal(completedAt, stored.UpdateTime);
        Assert.Equal(snapshot.ObjectiveTestResultJson, stored.ObjectiveTestResultJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedTerminalPayloadNeverFinalizesAnEarlierPassingSnapshot(bool ignoreUpdate)
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        var first = new ProjectARVRReuslt { SN = "same serial", Model = "first" };
        var last = new ProjectARVRReuslt { SN = first.SN, Model = "last", Result = false };
        manager.Save(first);
        int objectiveId = manager.SaveObjectiveTestResult(0, first, new ObjectiveTestResult { Msg = "previous passing snapshot" }, timing: null);
        ObjectiveTestResultRecord previous = Assert.IsType<ObjectiveTestResultRecord>(manager.StatisticsStore.GetRecord(objectiveId));
        manager.Save(last);
        string reject = ignoreUpdate ? "RAISE(IGNORE)" : "RAISE(ABORT, 'terminal payload rejected')";
        db.Ado.ExecuteCommand($$"""
            CREATE TRIGGER reject_terminal_summary BEFORE UPDATE OF "ObjectiveTestResultJsonGzip" ON "ObjectiveTestResultRecord"
            WHEN NEW."TotalResult" = 0
            BEGIN SELECT {{reject}}; END;
            """);
        string errorMessage = ignoreUpdate ? ResultJsonPayloadStorage.ObjectiveResultColumnName : "terminal payload rejected";
        var objective = new ObjectiveTestResult { TotalResult = false, Msg = "current failure" };
        Assert.Contains(errorMessage, Assert.ThrowsAny<Exception>(
            () => manager.SaveObjectiveTestResult(objectiveId, last, objective, timing: null)).Message);

        ObjectiveTestResultRecord snapshot = ObjectiveTestResultRecord.Create(last, objective);
        snapshot.Id = objectiveId;
        DateTime completedAt = DateTime.Now;
        Assert.Contains(errorMessage, Assert.ThrowsAny<Exception>(
            () => manager.FinalizeObjectiveTestResult(snapshot, completedAt)).Message);

        ObjectiveTestResultRecord stored = Assert.IsType<ObjectiveTestResultRecord>(manager.StatisticsStore.GetRecord(objectiveId));
        Assert.False(stored.IsFinalized);
        Assert.True(stored.TotalResult);
        Assert.Equal(first.Id, stored.ResultId);
        Assert.Equal(previous.UpdateTime, stored.UpdateTime);
        Assert.Equal(previous.ObjectiveTestResultJson, stored.ObjectiveTestResultJson);

        db.Ado.ExecuteCommand("DROP TRIGGER reject_terminal_summary;");
        Assert.Equal(1, manager.FinalizeObjectiveTestResult(snapshot, completedAt));
        ObjectiveTestResultRecord recovered = Assert.IsType<ObjectiveTestResultRecord>(manager.StatisticsStore.GetRecord(objectiveId));
        Assert.True(recovered.IsFinalized);
        Assert.False(recovered.TotalResult);
        Assert.Equal(last.Id, recovered.ResultId);
    }

    [Fact]
    public void FinalizationRecoversRejectedFirstSummaryWithoutDuplicatingAnotherSameSerialSession()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        DateTime startedAt = DateTime.Now.Date.AddDays(-1).AddHours(9);
        ObjectiveTestResult sibling = ObjectiveTestResult.StartSession(startedAt);
        ProjectARVRReuslt siblingStep = OwnedStep(sibling, "sibling");
        manager.Save(siblingStep);
        int siblingId = manager.SaveObjectiveTestResult(0, siblingStep, sibling, timing: null);
        ObjectiveTestResult session = ObjectiveTestResult.StartSession(startedAt);
        ProjectARVRReuslt last = OwnedStep(session, "recover summary");
        last.Result = false;
        manager.Save(last);
        session.TotalResult = false;
        session.Msg = "latest failure";

        db.Ado.ExecuteCommand("""
            CREATE TRIGGER reject_first_terminal BEFORE UPDATE OF "ObjectiveTestResultJsonGzip" ON "ObjectiveTestResultRecord"
            WHEN NEW."LastModel" = 'recover summary'
            BEGIN SELECT RAISE(ABORT, 'synthetic terminal payload rejected'); END;
            """);
        Assert.Contains("synthetic terminal payload rejected", Assert.ThrowsAny<Exception>(
            () => manager.SaveObjectiveTestResult(0, last, session, timing: null)).Message);

        ObjectiveTestResultRecord snapshot = ObjectiveTestResultRecord.Create(last, session);
        DateTime completedAt = startedAt.AddMinutes(2);
        Assert.Contains("synthetic terminal payload rejected", Assert.ThrowsAny<Exception>(
            () => manager.FinalizeObjectiveTestResult(snapshot, completedAt)).Message);
        Assert.Equal(0, snapshot.Id);
        Assert.Equal(siblingId, Assert.Single(db.Queryable<ObjectiveTestResultRecord>().ToList()).Id);
        Assert.True(db.Queryable<ProjectARVRReuslt>().Any(step => step.Id == last.Id));

        db.Ado.ExecuteCommand("DROP TRIGGER reject_first_terminal;");
        Assert.Equal(1, manager.FinalizeObjectiveTestResult(snapshot, completedAt));
        Assert.True(snapshot.Id > 0);
        ObjectiveTestResultRecord recovered = Assert.IsType<ObjectiveTestResultRecord>(manager.StatisticsStore.GetRecord(snapshot.Id));
        Assert.Equal(last.Id, recovered.ResultId);
        Assert.Equal(session.ObjectiveSessionKey, recovered.ObjectiveSessionKey);
        Assert.True(recovered.IsFinalized);
        Assert.False(recovered.TotalResult);
        Assert.Equal(startedAt, recovered.CreateTime);
        Assert.Equal(completedAt, recovered.UpdateTime);
        Assert.Equal("latest failure", recovered.Msg);
        Assert.Equal(snapshot.ObjectiveTestResultJson, recovered.ObjectiveTestResultJson);

        session.TotalResult = true;
        Assert.Equal(0, manager.FinalizeObjectiveTestResult(ObjectiveTestResultRecord.Create(last, session), completedAt.AddSeconds(1)));
        Assert.Equal(2, db.Queryable<ObjectiveTestResultRecord>().Count());
        Assert.False(db.Queryable<ObjectiveTestResultRecord>().InSingle(snapshot.Id).TotalResult);
        ObjectiveTestResultRecord untouched = db.Queryable<ObjectiveTestResultRecord>().InSingle(siblingId);
        Assert.False(untouched.IsFinalized);
        Assert.Equal(siblingStep.Id, untouched.ResultId);
        Assert.Equal(sibling.ObjectiveSessionKey, untouched.ObjectiveSessionKey);
    }

    [Fact]
    public void IdlessFinalizationResolvesItsExistingSummaryAndKnownMissingIdDoesNotRecreateIt()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        DateTime startedAt = DateTime.Now.Date.AddDays(-1).AddHours(9);
        ObjectiveTestResult session = ObjectiveTestResult.StartSession(startedAt);
        ProjectARVRReuslt first = OwnedStep(session, "first");
        manager.Save(first);
        int existingId = manager.SaveObjectiveTestResult(0, first, session, timing: null);
        ProjectARVRReuslt last = OwnedStep(session, "late");
        manager.Save(last);
        var unbound = new ProjectARVRReuslt { SN = last.SN, Model = "legacy" };
        manager.Save(unbound);

        DateTime completedAt = startedAt.AddMinutes(3);
        ObjectiveTestResultRecord wrongStep = ObjectiveTestResultRecord.Create(last, session);
        wrongStep.ResultId = unbound.Id;
        Assert.Equal(0, manager.FinalizeObjectiveTestResult(wrongStep, completedAt));
        ObjectiveTestResultRecord wrongSerial = ObjectiveTestResultRecord.Create(last, session);
        wrongSerial.SN += " other";
        Assert.Equal(0, manager.FinalizeObjectiveTestResult(wrongSerial, completedAt));
        Assert.Equal(0, manager.FinalizeObjectiveTestResult(ObjectiveTestResultRecord.Create(unbound, new ObjectiveTestResult()), completedAt));

        session.SessionStartTime = startedAt.AddMinutes(1);
        session.Msg = "final";
        ObjectiveTestResultRecord terminal = ObjectiveTestResultRecord.Create(last, session);
        Assert.Equal(1, manager.FinalizeObjectiveTestResult(terminal, completedAt));
        Assert.Equal(existingId, terminal.Id);
        ObjectiveTestResultRecord stored = Assert.Single(db.Queryable<ObjectiveTestResultRecord>().ToList());
        Assert.Equal(startedAt, stored.CreateTime);
        Assert.True(stored.IsFinalized);
        Assert.Equal(last.Id, stored.ResultId);
        Assert.Equal("final", stored.Msg);

        db.Deleteable<ObjectiveTestResultRecord>().Where(item => item.Id == existingId).ExecuteCommand();
        Assert.Equal(0, manager.FinalizeObjectiveTestResult(terminal, completedAt));
        Assert.Empty(db.Queryable<ObjectiveTestResultRecord>().ToList());
    }

    [Fact]
    public void InterleavedSameSerialSessionsPersistTheirKeysBeforeSummaryAndRejectRebinding()
    {
        using var database = new TemporaryPayloadDatabase();
        using var firstManager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var secondManager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        DateTime started = DateTime.Now;
        ObjectiveTestResult first = ObjectiveTestResult.StartSession(started);
        ObjectiveTestResult second = ObjectiveTestResult.StartSession(started);
        Assert.True(Guid.TryParseExact(first.ObjectiveSessionKey, "N", out _));
        Assert.True(Guid.TryParseExact(second.ObjectiveSessionKey, "N", out _));
        Assert.NotEqual(first.ObjectiveSessionKey, second.ObjectiveSessionKey);

        ProjectARVRReuslt a1 = OwnedStep(first, "A1");
        firstManager.Save(a1);
        Assert.Equal(first.ObjectiveSessionKey, db.Queryable<ProjectARVRReuslt>().InSingle(a1.Id).ObjectiveSessionKey);
        Assert.False(db.Queryable<ObjectiveTestResultRecord>().Any());
        int firstId = firstManager.SaveObjectiveTestResult(0, a1, first, timing: null);

        ProjectARVRReuslt b1 = OwnedStep(second, "B1");
        secondManager.Save(b1);
        int secondId = secondManager.SaveObjectiveTestResult(0, b1, second, timing: null);
        ProjectARVRReuslt a2 = OwnedStep(first, "A2");
        a2.Result = false;
        firstManager.Save(a2);
        Assert.Equal(firstId, firstManager.SaveObjectiveTestResult(firstId, a2, first, timing: null));
        Assert.Equal(firstId, firstManager.SaveObjectiveTestResult(0, a2, first, timing: null));

        ProjectARVRReuslt conflictingStep = OwnedStep(first, "other owner update");
        conflictingStep.Id = b1.Id;
        firstManager.Save(conflictingStep);
        Assert.Equal("B1", db.Queryable<ProjectARVRReuslt>().InSingle(b1.Id).Model);
        Assert.Throws<InvalidOperationException>(() => firstManager.SaveObjectiveTestResult(firstId, conflictingStep, first, timing: null));
        Assert.Throws<InvalidOperationException>(() => firstManager.SaveObjectiveTestResult(firstId, b1, second, timing: null));
        Assert.Throws<InvalidOperationException>(() => firstManager.SaveObjectiveTestResult(firstId, b1, first, timing: null));

        var legacy = new ProjectARVRReuslt { SN = a1.SN, Model = "legacy" };
        firstManager.Save(legacy);
        int legacyId = firstManager.SaveObjectiveTestResult(0, legacy, new ObjectiveTestResult(), timing: null);
        Assert.Null(db.Queryable<ProjectARVRReuslt>().InSingle(legacy.Id).ObjectiveSessionKey);
        Assert.Null(db.Queryable<ObjectiveTestResultRecord>().InSingle(legacyId).ObjectiveSessionKey);
        Assert.Equal([first.ObjectiveSessionKey, second.ObjectiveSessionKey, first.ObjectiveSessionKey, null],
            db.Queryable<ProjectARVRReuslt>().OrderBy(step => step.Id).ToList().Select(step => step.ObjectiveSessionKey));
        ObjectiveTestResultRecord storedFirst = db.Queryable<ObjectiveTestResultRecord>().InSingle(firstId);
        Assert.Equal(first.ObjectiveSessionKey, storedFirst.ObjectiveSessionKey);
        Assert.Equal(second.ObjectiveSessionKey, db.Queryable<ObjectiveTestResultRecord>().InSingle(secondId).ObjectiveSessionKey);
        Assert.Equal(a2.Id, storedFirst.ResultId);
        Assert.Equal(b1.Id, db.Queryable<ObjectiveTestResultRecord>().InSingle(secondId).ResultId);
        Assert.Equal(3, db.Queryable<ObjectiveTestResultRecord>().Count());

        Assert.DoesNotContain("ObjectiveSessionKey", Newtonsoft.Json.JsonConvert.SerializeObject(first));
        Assert.DoesNotContain("ObjectiveSessionKey", Newtonsoft.Json.JsonConvert.SerializeObject(a1));
        Assert.DoesNotContain("ObjectiveSessionKey", Newtonsoft.Json.JsonConvert.SerializeObject(storedFirst));
        Assert.DoesNotContain("ObjectiveSessionKey", System.Text.Json.JsonSerializer.Serialize(a1));
        Assert.DoesNotContain("ObjectiveSessionKey", System.Text.Json.JsonSerializer.Serialize(storedFirst));
    }

    [Fact]
    public void RetryingTerminalWriteKeepsItsOwnerAfterAnotherSameSerialSessionCompletes()
    {
        using var database = new TemporaryPayloadDatabase();
        using var firstManager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var secondManager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        using var db = database.CreateClient();
        ObjectiveTestResult first = ObjectiveTestResult.StartSession(DateTime.Now);
        ObjectiveTestResult second = ObjectiveTestResult.StartSession(DateTime.Now);
        ProjectARVRReuslt earlyStep = OwnedStep(first, "A1");
        firstManager.Save(earlyStep);
        int firstId = firstManager.SaveObjectiveTestResult(0, earlyStep, first, timing: null);
        ProjectARVRReuslt secondStep = OwnedStep(second, "B1");
        secondManager.Save(secondStep);
        int secondId = secondManager.SaveObjectiveTestResult(0, secondStep, second, timing: null);
        ProjectARVRReuslt lateStep = OwnedStep(first, "A2");
        lateStep.Result = false;
        firstManager.Save(lateStep);

        first.TotalResult = false;
        first.Msg = "A retry";
        var firstSnapshot = ObjectiveTestResultRecord.Create(lateStep, first);
        firstSnapshot.Id = firstId;
        var secondSnapshot = ObjectiveTestResultRecord.Create(secondStep, second);
        db.Ado.ExecuteCommand("""
            CREATE TRIGGER reject_first_terminal BEFORE UPDATE OF "ObjectiveTestResultJsonGzip" ON "ObjectiveTestResultRecord"
            WHEN NEW."LastModel" = 'A2' AND NEW."IsFinalized" = 1
            BEGIN SELECT RAISE(ABORT, 'retry session A'); END;
            """);

        DateTime completedAt = DateTime.Now;
        Assert.Contains("retry session A", Assert.ThrowsAny<Exception>(
            () => firstManager.FinalizeObjectiveTestResult(firstSnapshot, completedAt)).Message);
        Assert.False(db.Queryable<ObjectiveTestResultRecord>().InSingle(firstId).IsFinalized);
        secondSnapshot.Id = firstId;
        Assert.Equal(0, secondManager.FinalizeObjectiveTestResult(secondSnapshot, completedAt));
        secondSnapshot.Id = secondId;
        Assert.Equal(1, secondManager.FinalizeObjectiveTestResult(secondSnapshot, completedAt));

        db.Ado.ExecuteCommand("DROP TRIGGER reject_first_terminal;");
        Assert.Equal(1, firstManager.FinalizeObjectiveTestResult(firstSnapshot, completedAt));
        ObjectiveTestResultRecord storedFirst = db.Queryable<ObjectiveTestResultRecord>().InSingle(firstId);
        ObjectiveTestResultRecord storedSecond = db.Queryable<ObjectiveTestResultRecord>().InSingle(secondId);
        Assert.True(storedFirst.IsFinalized);
        Assert.False(storedFirst.TotalResult);
        Assert.Equal(lateStep.Id, storedFirst.ResultId);
        Assert.Equal(first.ObjectiveSessionKey, storedFirst.ObjectiveSessionKey);
        Assert.True(storedSecond.IsFinalized);
        Assert.True(storedSecond.TotalResult);
        Assert.Equal(secondStep.Id, storedSecond.ResultId);
        Assert.Equal(second.ObjectiveSessionKey, storedSecond.ObjectiveSessionKey);
    }

    private static ProjectARVRReuslt OwnedStep(ObjectiveTestResult session, string model) => new()
    {
        SN = "same serial",
        Model = model,
        ObjectiveSessionKey = session.ObjectiveSessionKey,
    };

    [Fact]
    public async Task DeleteSelectedStepChecksItsSnapshotAndOnlyDeletesTheLocalResult()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        const string json = "{\"status\":\"original\"}";
        var selected = new ProjectARVRReuslt { SN = "test-run", Code = "same-code", Model = "selected", BatchId = 88, ViewResultJson = json };
        var neighbor = new ProjectARVRReuslt { SN = selected.SN, Code = selected.Code, Model = "neighbor", BatchId = 88, ViewResultJson = json };
        manager.Save(selected);
        manager.Save(neighbor);
        int objectiveId = manager.SaveObjectiveTestResult(0, neighbor, new ObjectiveTestResult(), timing: null);
        using (var db = database.CreateClient())
        {
            db.CodeFirst.InitTables<MeasureBatchModel>();
            Assert.Equal(selected.Id, db.Insertable(new MeasureBatchModel { Code = "same-numeric-id" }).ExecuteReturnIdentity());
        }

        ArvrResultIdentity selection = ArvrResultIdentity.From(selected);
        Assert.False(manager.DeleteResult(selection with { CreateTime = selection.CreateTime.AddMinutes(-1) }));
        Assert.Contains(selected, manager.ViewResluts);
        Assert.True(manager.DeleteResult(selection));
        Assert.DoesNotContain(selected, manager.ViewResluts);
        Assert.False(manager.DeleteResult(selection));

        manager.LoadAll();
        Assert.Equal(neighbor.Id, Assert.Single(manager.ViewResluts).Id);
        Assert.Null(await manager.ReadHistoricalViewResultJsonAsync(selected.Id, default));
        Assert.Equal(json, await manager.ReadHistoricalViewResultJsonAsync(neighbor.Id, default));
        using (var db = database.CreateClient())
        {
            Assert.Equal("same-numeric-id", db.Queryable<MeasureBatchModel>().First(r => r.Id == selected.Id).Code);
            Assert.Equal(objectiveId, Assert.Single(db.Queryable<ObjectiveTestResultRecord>().ToList()).Id);
        }
    }

    [Fact]
    public async Task HistoricalSelectionReadsCommittedPayloadsAndRecoversAfterCancellationOrCorruption()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        const string json = "{\"result\":\"历史详情🧪\"}";
        int validId;
        int corruptId;
        using (SqlSugarClient db = database.CreateClient())
        {
            validId = db.Insertable(new ProjectARVRReuslt { SN = "history" }).ExecuteReturnIdentity();
            corruptId = db.Insertable(new ProjectARVRReuslt { SN = "corrupt" }).ExecuteReturnIdentity();
            ResultJsonPayloadStorage.SaveViewResultPayload(db, validId, ResultJsonPayloadStorage.Compress(json));
            db.Ado.ExecuteCommand(
                $"UPDATE \"ARVRReuslt\" SET \"{ResultJsonPayloadStorage.ViewResultColumnName}\" = X'00010203' WHERE \"Id\" = @id;",
                new SugarParameter("@id", corruptId));
        }

        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.ReadHistoricalViewResultJsonAsync(validId, canceled.Token));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.ReadHistoricalViewResultJsonAsync(corruptId, default));
        Assert.Equal(json, await manager.ReadHistoricalViewResultJsonAsync(validId, default));
        Assert.Null(await manager.ReadHistoricalViewResultJsonAsync(int.MaxValue, default));
    }

    [Fact]
    public async Task ObjectiveExportReadsCommittedDetailsWhileTheWriterHoldsMaintenance()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        const string serial = "same-batch-serial";
        const string originalJson = """{"status":"original"}""";
        const string updatedJson = """{"status":"updated"}""";
        var previous = new ProjectARVRReuslt { SN = serial };
        manager.Save(previous);
        manager.SaveObjectiveTestResult(0, previous, new ObjectiveTestResult(), timing: null);
        var first = new ProjectARVRReuslt { SN = serial, Model = "original", ViewResultJson = originalJson };
        manager.Save(first);
        manager.Save(new ProjectARVRReuslt { SN = "other-serial" });
        var last = new ProjectARVRReuslt { SN = serial, Model = "last", ViewResultJson = originalJson };
        manager.Save(last);
        int objectiveId = manager.SaveObjectiveTestResult(0, last, new ObjectiveTestResult(), timing: null);

        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWriter = new ManualResetEventSlim();
        Task writer = Task.Factory.StartNew(() => ResultJsonPayloadStorage.RunDatabaseMaintenance(() =>
        {
            using SqlSugarClient db = database.CreateClient();
            db.Ado.BeginTran();
            db.Ado.ExecuteCommand("""UPDATE "ARVRReuslt" SET "Model" = 'updated' WHERE "Id" = @id;""",
                new SugarParameter("@id", first.Id));
            ResultJsonPayloadStorage.SaveViewResultPayload(db, first.Id, ResultJsonPayloadStorage.Compress(updatedJson));
            pending.SetResult();
            if (!releaseWriter.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The reader did not release the fixture writer.");
            db.Ado.CommitTran();
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
            IReadOnlyList<ProjectARVRReuslt> rows = await Task.Run(() => manager.GetObjectiveTestFlowResults(objectiveId))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(writer.IsCompleted);
            Assert.Equal([first.Id, last.Id], rows.Select(row => row.Id));
            Assert.Equal("original", rows[0].Model);
            Assert.All(rows, row => Assert.Equal(originalJson, row.ViewResultJson));
        }
        finally
        {
            releaseWriter.Set();
            await writer;
        }

        IReadOnlyList<ProjectARVRReuslt> committed = manager.GetObjectiveTestFlowResults(objectiveId);
        Assert.Equal("updated", committed[0].Model);
        Assert.Equal(updatedJson, committed[0].ViewResultJson);
        Assert.Equal(originalJson, committed[1].ViewResultJson);
    }

    [Fact]
    public void LuxExportLoadsOnlyCompletedMtfAndChessboardPayloads()
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        const string mtfJson = """{"MTFDetailViewReslut":{"MTFResult":{"resultChild":[{"name":"Center_0F","childRects":[{"mtfValue":0.1},{"mtfValue":0.2}]}]}}}""";
        const string chessboardJson = """{"PoixyuvDatas":[{"Name":"P1","Y":5}]}""";
        ProjectARVRReuslt SaveStep(string type, string json, FlowStatus status = FlowStatus.Completed)
        {
            var step = new ProjectARVRReuslt { SN = "batch", ProcessTypeFullName = type, FlowStatus = status, ViewResultJson = json };
            manager.Save(step);
            return step;
        }

        var mtf048 = SaveStep(typeof(MTFHV048Process).FullName!, mtfJson);
        var mtf058 = SaveStep(typeof(MTFHV058Process).FullName!, mtfJson);
        var chessboard = SaveStep(typeof(ChessboardDynamicProcess).FullName!, chessboardJson);
        var other = SaveStep("other-process", "{}");
        var failed = SaveStep(typeof(MTFHV058Process).FullName!, mtfJson, FlowStatus.Failed);
        var result = new ObjectiveTestResult { MTFHV048TestResults = [new()], MTFHV058TestResults = [new()] };
        int objectiveId = manager.SaveObjectiveTestResult(0, failed, result, timing: null);

        var full = manager.GetObjectiveTestFlowResults(objectiveId);
        Assert.All(full, row => Assert.NotNull(row.ViewResultJson));
        using var db = database.CreateClient();
        db.Ado.ExecuteCommand(
            $"UPDATE \"ARVRReuslt\" SET \"{ResultJsonPayloadStorage.ViewResultColumnName}\" = X'00010203' WHERE \"Id\" = @id;",
            new SugarParameter("@id", other.Id));
        Assert.Throws<InvalidDataException>(() => manager.GetObjectiveTestFlowResults(objectiveId));

        var selected = manager.ReadObjectiveTestFlowResults(objectiveId, LuxCsvProjector.RequiresFlowPayload);
        Assert.Equal(full.Select(row => row.Id), selected.Select(row => row.Id));
        Assert.Equal([mtf048.Id, mtf058.Id, chessboard.Id], selected.Where(row => row.ViewResultJson != null).Select(row => row.Id));
        var expected = LuxCsvProjector.CollectRows(result, LuxCsvFormat.Current, full);
        Assert.Equal(2, expected.Count(row => row.TestItem == "P1_H1" && row.TestValue == "0.2"));
        Assert.Contains(expected, row => row.TestScreen == "Chessboard" && row.TestItem == "P1(Lv)" && row.TestValue == "5");
        Assert.Equal(expected, LuxCsvProjector.CollectRows(result, LuxCsvFormat.Current, selected));
    }

    [Fact]
    public void LiveListEvictionPreservesHistoryAndAnExportStillOwningTheResult()
    {
        using var database = new TemporaryPayloadDatabase();
        var store = new ResultStatisticsDataStore(database.Path);
        store.InitializeSchema();
        const string json = "{\"result\":\"历史结果仍可回看\"}";
        var exporting = new ProjectARVRReuslt { SN = "old", ViewResultJson = json };
        using (SqlSugarClient db = database.CreateClient())
        {
            exporting.Id = db.Insertable(exporting).ExecuteReturnIdentity();
            ResultJsonPayloadStorage.SaveViewResultPayload(db, exporting.Id, ResultJsonPayloadStorage.Compress(json));
        }

        var live = new System.Collections.ObjectModel.ObservableCollection<ProjectARVRReuslt>();
        ViewResultManager.AddLiveResult(live, exporting);
        ProjectARVRReuslt latest = null!;
        for (int i = 0; i < ViewResultManager.MaximumLiveResults; i++)
            ViewResultManager.AddLiveResult(live, latest = new ProjectARVRReuslt { SN = i.ToString() });

        Assert.Equal(ViewResultManager.MaximumLiveResults, live.Count);
        Assert.Same(latest, live[0]);
        Assert.DoesNotContain(exporting, live);
        Assert.Equal(json, exporting.ViewResultJson);
        Assert.Equal(json, store.LoadViewResultJson(new ProjectARVRReuslt { Id = exporting.Id }));
    }

    [Theory]
    [InlineData("{\"name\":\"中文结果\",\"value\":123.45}")]
    [InlineData("{\"emoji\":\"测试🧪\",\"items\":[1,2,3]}")]
    public void GzipPayloadRoundTripsExactly(string json)
    {
        byte[] payload = Assert.IsType<byte[]>(ResultJsonPayloadStorage.Compress(json));

        Assert.Equal(json, ResultJsonPayloadStorage.Decompress(payload));
    }

    [Fact]
    public void GzipPayloadPreservesUtf8BytesAcrossEncodingBuffers()
    {
        const string prefix = "{\"text\":\"";
        string json = prefix + new string('a', 4095 - prefix.Length) + "🧪" + new string('中', 4096) + "\"}";

        byte[] payload = Assert.IsType<byte[]>(ResultJsonPayloadStorage.Compress(json));

        using var gzip = new GZipStream(new MemoryStream(payload), CompressionMode.Decompress);
        using var utf8 = new MemoryStream();
        gzip.CopyTo(utf8);
        Assert.Equal(Encoding.UTF8.GetBytes(json), utf8.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeGzipPayloadPreservesCharactersAcrossConcatenatedMembers(bool detectBom)
    {
        string first = new string('x', 32767) + "🧪";
        string second = new string('中', 65536) + "完成";
        byte[] firstMember = Assert.IsType<byte[]>(ResultJsonPayloadStorage.Compress(detectBom ? "\uFEFF" + first : first));
        byte[] secondMember = Assert.IsType<byte[]>(ResultJsonPayloadStorage.Compress(second));
        byte[] joined = [.. firstMember, .. secondMember];

        Assert.Equal(first + second, ResultJsonPayloadStorage.Decompress(joined, detectBom));
        byte[] shortMember = Assert.IsType<byte[]>(ResultJsonPayloadStorage.Compress("尾段"));
        Assert.Equal(first + second + "尾段", ResultJsonPayloadStorage.Decompress([.. joined, .. shortMember], detectBom));

        byte[] corrupt = (byte[])joined.Clone();
        corrupt[^8] ^= 1;
        Assert.Throws<InvalidDataException>(() => ResultJsonPayloadStorage.Decompress(corrupt, detectBom));
        Assert.Equal(first + second, ResultJsonPayloadStorage.Decompress(joined, detectBom));
    }

    [Fact]
    public void SmallGzipPayloadRejectsAForgedLargeFooterSize()
    {
        const string json = "{\"value\":1}";
        byte[] payload = Assert.IsType<byte[]>(ResultJsonPayloadStorage.Compress(json));
        byte[] corrupt = (byte[])payload.Clone();
        Array.Fill(corrupt, byte.MaxValue, corrupt.Length - sizeof(uint), sizeof(uint));

        Assert.Throws<InvalidDataException>(() => ResultJsonPayloadStorage.Decompress(corrupt));
        Assert.Equal(json, ResultJsonPayloadStorage.Decompress(payload));
    }

    [Fact]
    public void BulkGzipDecodingMatchesIndividualReadsAcrossBufferBoundaries()
    {
        using var database = new TemporaryPayloadDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        using SqlSugarClient db = database.CreateClient();
        const int bufferLength = 16 * 1024;
        string[] inputs =
        [
            new string('x', bufferLength),
            new string('a', bufferLength - 1) + "🧪" + new string('中', bufferLength),
            "\uFEFF{\"result\":\"下一条🧪\"}",
        ];
        var results = new List<ProjectARVRReuslt>();
        foreach (string input in inputs)
        {
            var result = new ProjectARVRReuslt { SN = "bulk" };
            result.Id = db.Insertable(result).ExecuteReturnIdentity();
            ResultJsonPayloadStorage.SaveViewResultPayload(db, result.Id, ResultJsonPayloadStorage.Compress(input));
            results.Add(result);
        }

        string?[] expected = results.Select(result => ResultJsonPayloadStorage.LoadViewResultJson(db, result.Id)).ToArray();
        ResultJsonPayloadStorage.LoadViewResultJsons(db, results);
        Assert.Equal(expected, results.Select(result => result.ViewResultJson));

        db.Ado.ExecuteCommand($"UPDATE \"ARVRReuslt\" SET \"{ResultJsonPayloadStorage.ViewResultColumnName}\" = X'00010203' WHERE \"Id\" = @id;",
            new SugarParameter("@id", results[^1].Id));
        Assert.Throws<InvalidDataException>(() => ResultJsonPayloadStorage.LoadViewResultJsons(db, results));
    }

    [Fact]
    public void BatchViewPayloadsReleaseSharedFlowJsonAfterItsLastGroup()
    {
        using var database = new TemporaryPayloadDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        using SqlSugarClient db = database.CreateClient();
        var shared = new ProjectARVRReuslt { SN = "shared" };
        shared.Id = db.Insertable(shared).ExecuteReturnIdentity();
        const string json = """{"result":"报告🧪"}""";
        ResultJsonPayloadStorage.SaveViewResultPayload(db, shared.Id, ResultJsonPayloadStorage.Compress(json));
        var payloads = ResultJsonPayloadStorage.ReadBatchViewPayloads(db, [shared, shared], offline: null);

        Assert.Null(shared.ViewResultJson);
        payloads.Decode([shared]);
        string first = Assert.IsType<string>(shared.ViewResultJson);
        Assert.Equal(json, first);
        payloads.Release([shared]);
        payloads.Decode([shared]);
        Assert.Same(first, shared.ViewResultJson);
        payloads.Release([shared]);
        Assert.Null(shared.ViewResultJson);
    }

    [Fact]
    public void NewSchemaContainsOnlyCompressedPayloadColumns()
    {
        using var database = new TemporaryPayloadDatabase();

        new ResultStatisticsDataStore(database.Path).InitializeSchema();

        Dictionary<string, string> viewColumns = database.QueryColumns("ARVRReuslt");
        Dictionary<string, string> objectiveColumns = database.QueryColumns("ObjectiveTestResultRecord");
        Assert.Equal("BLOB", viewColumns[ResultJsonPayloadStorage.ViewResultColumnName]);
        Assert.Equal("BLOB", objectiveColumns[ResultJsonPayloadStorage.ObjectiveResultColumnName]);
        Assert.DoesNotContain(nameof(ProjectARVRReuslt.ViewResultJson), viewColumns.Keys);
        Assert.DoesNotContain(nameof(ObjectiveTestResultRecord.ObjectiveTestResultJson), objectiveColumns.Keys);
    }

    [Fact]
    public void MetadataQueriesDoNotLoadPayloadsUntilExplicitlyRequested()
    {
        using var database = new TemporaryPayloadDatabase();
        var store = new ResultStatisticsDataStore(database.Path);
        store.InitializeSchema();
        const string viewJson = "{\"flow\":\"MTF\",\"text\":\"按需读取\"}";
        const string objectiveJson = "{\"totalResult\":true,\"text\":\"整组结果\"}";

        int viewId;
        int objectiveId;
        using (SqlSugarClient db = database.CreateClient())
        {
            var view = new ProjectARVRReuslt
            {
                SN = "SN-PAYLOAD",
                Model = "MTF",
                ViewResultJson = viewJson,
            };
            viewId = db.Insertable(view).ExecuteReturnIdentity();
            ResultJsonPayloadStorage.SaveViewResultPayload(db, viewId, ResultJsonPayloadStorage.Compress(viewJson));

            var objective = new ObjectiveTestResultRecord
            {
                SN = "SN-PAYLOAD",
                LastCode = "CODE",
                LastModel = "MTF",
                LastFlowStatus = "Completed",
                ObjectiveTestResultJson = objectiveJson,
            };
            objectiveId = db.Insertable(objective).ExecuteReturnIdentity();
            ResultJsonPayloadStorage.SaveObjectiveTestResultPayload(db, objectiveId, ResultJsonPayloadStorage.Compress(objectiveJson));

            ProjectARVRReuslt metadataView = db.Queryable<ProjectARVRReuslt>().InSingle(viewId);
            ObjectiveTestResultRecord metadataObjective = db.Queryable<ObjectiveTestResultRecord>().InSingle(objectiveId);
            Assert.Null(metadataView.ViewResultJson);
            Assert.Null(metadataObjective.ObjectiveTestResultJson);
        }

        Assert.Equal("blob", database.ExecuteScalarString(
            $"SELECT typeof(\"{ResultJsonPayloadStorage.ViewResultColumnName}\") FROM \"ARVRReuslt\" WHERE \"Id\" = {viewId};"));
        Assert.Equal("blob", database.ExecuteScalarString(
            $"SELECT typeof(\"{ResultJsonPayloadStorage.ObjectiveResultColumnName}\") FROM \"ObjectiveTestResultRecord\" WHERE \"Id\" = {objectiveId};"));

        // Simulate a later application start. CodeFirst must preserve the unmapped BLOB columns and their data.
        var restartedStore = new ResultStatisticsDataStore(database.Path);
        restartedStore.InitializeSchema();
        var lazyView = new ProjectARVRReuslt { Id = viewId };
        Assert.Equal(viewJson, restartedStore.LoadViewResultJson(lazyView));
        Assert.Equal(objectiveJson, restartedStore.GetRecord(objectiveId)?.ObjectiveTestResultJson);
        Assert.Equal(objectiveJson, Assert.Single(restartedStore.GetRecords([objectiveId])).ObjectiveTestResultJson);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(420)]
    public void SavingObjectiveResultPersistsTheExactUtf8Json(int itemCount)
    {
        using var database = new TemporaryPayloadDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        DateTime startedAt = DateTime.Now.AddMinutes(-1);
        var objective = ObjectiveTestResult.StartSession(startedAt);
        objective.Msg = "批次 \"历史\"\r\n🧪";
        objective.TotalResult = false;
        objective.DynamicTestResults["MTF 主画面"] = new(Enumerable.Range(0, itemCount).Select(index => new ObjectiveTestItem
        {
            Name = $"条目 {index}🧪",
            Value = index % 2 == 0 ? index * 0.17d : double.PositiveInfinity,
            TestValue = index % 2 == 0 ? string.Empty : "\uD800\"",
            Unit = "光强",
            LowLimit = 0,
            UpLimit = 40,
        }));
        objective.DynamicPoixyuvDatas["White"] = [new PoixyuvData { Name = "左上", Y = 12.45, u = 0.21 }];
        var flow = new ProjectARVRReuslt { SN = "fixture", ObjectiveSessionKey = objective.ObjectiveSessionKey };
        manager.Save(flow);

        string expectedText = JsonConvert.SerializeObject(objective);
        Assert.Equal(expectedText, ObjectiveTestResultRecord.Create(flow, objective).ObjectiveTestResultJson);
        int id = manager.SaveObjectiveTestResult(0, flow, objective, timing: null);
        using var db = database.CreateClient();
        byte[] payload = Assert.IsType<byte[]>(db.Ado.GetScalar(
            "SELECT ObjectiveTestResultJsonGzip FROM ObjectiveTestResultRecord WHERE Id = @id;", new SugarParameter("@id", id)));
        using var gzip = new GZipStream(new MemoryStream(payload), CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        gzip.CopyTo(decoded);

        Assert.Equal(Encoding.UTF8.GetBytes(expectedText), decoded.ToArray());
        ObjectiveTestResultRecord record = Assert.IsType<ObjectiveTestResultRecord>(manager.StatisticsStore.GetRecord(id));
        Assert.Equal(startedAt, record.CreateTime);
        Assert.Equal(flow.Id, record.ResultId);
        Assert.Equal(objective.ObjectiveSessionKey, record.ObjectiveSessionKey);
        Assert.False(record.TotalResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineHistoryPreservesLegacyAndGzipPayloadsAcrossReadFailures(bool hasGzip)
    {
        using var database = new TemporaryPayloadDatabase();
        const string legacy = """{"value":"原始正文🧪"}""";
        const string compressed = """{"value":"UTF-16 正文"}""";
        byte[] encoded;
        using (var output = new MemoryStream())
        {
            using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
            {
                gzip.Write(Encoding.Unicode.Preamble);
                gzip.Write(Encoding.Unicode.GetBytes(compressed));
            }
            encoded = output.ToArray();
        }

        using (var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            string objectiveGzip = hasGzip ? ", ObjectiveTestResultJsonGzip BLOB" : string.Empty;
            string flowGzip = hasGzip ? ", ViewResultJsonGzip BLOB" : string.Empty;
            command.CommandText = $"""
                CREATE TABLE ObjectiveTestResultRecord(Id INTEGER PRIMARY KEY, SN TEXT, ResultId INTEGER, BatchId INTEGER,
                    CreateTime TEXT, UpdateTime TEXT, TotalResult INTEGER, ObjectiveTestResultJson TEXT{objectiveGzip});
                CREATE TABLE ARVRReuslt(Id INTEGER PRIMARY KEY, SN TEXT, BatchId INTEGER, Model TEXT, CreateTime TEXT,
                    RunTime INTEGER, ViewResultJson TEXT{flowGzip});
                """;
            command.ExecuteNonQuery();
            Insert(1, legacy, encoded);
            Insert(2, legacy, []);
            Insert(3, null, null);
            Insert(4, legacy, [0x00, 0x01, 0x02, 0x03]);

            void Insert(int id, string? text, byte[]? blob)
            {
                string gzipValue = hasGzip ? ", @gzip" : string.Empty;
                command.CommandText = $"""
                    INSERT INTO ObjectiveTestResultRecord VALUES(@id,'offline SN',@id,31,'2026-11-28 07:00:00.1234567',
                        '2026-11-28 07:00:04.2345678',1,@text{gzipValue});
                    INSERT INTO ARVRReuslt VALUES(@id,'offline SN',31,'White','2026-11-28 07:00:00.1234567',45,@text{gzipValue});
                    """;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("@id", id);
                command.Parameters.AddWithValue("@text", (object?)text ?? DBNull.Value);
                if (hasGzip)
                    command.Parameters.AddWithValue("@gzip", (object?)blob ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
        }

        var store = new ResultStatisticsDataStore(database.Path, readOnly: true);
        if (hasGzip)
        {
            Assert.Throws<InvalidDataException>(() => store.GetRecord(4));
            Assert.Throws<InvalidDataException>(() => store.LoadViewResultJson(new ProjectARVRReuslt { Id = 4 }));
        }
        ObjectiveTestResultRecord record = Assert.IsType<ObjectiveTestResultRecord>(store.GetRecord(1));
        Assert.Equal("offline SN", record.SN);
        Assert.Equal(31, record.BatchId);
        Assert.Equal(new DateTime(2026, 11, 28, 7, 0, 0).AddTicks(1_234_567), record.CreateTime);
        Assert.Equal(hasGzip ? compressed : legacy, record.ObjectiveTestResultJson);
        Assert.Equal(hasGzip ? compressed : legacy, store.LoadViewResultJson(new ProjectARVRReuslt { Id = 1 }));
        Assert.Equal(legacy, store.GetRecord(2)?.ObjectiveTestResultJson);
        Assert.Equal(legacy, store.LoadViewResultJson(new ProjectARVRReuslt { Id = 2 }));
        Assert.Equal(string.Empty, store.GetRecord(3)?.ObjectiveTestResultJson);
        Assert.Equal(string.Empty, store.LoadViewResultJson(new ProjectARVRReuslt { Id = 3 }));
        Assert.Null(store.GetRecord(99));
        Assert.Equal(string.Empty, store.LoadViewResultJson(new ProjectARVRReuslt { Id = 99 }));
    }

    [Fact]
    public async Task OfflineBatchMetadataAndPayloadComeFromTheSameWalSnapshot()
    {
        using var database = new TemporaryPayloadDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        int id;
        using (var db = database.CreateClient())
        {
            id = db.Insertable(new ObjectiveTestResultRecord { SN = "A" }).ExecuteReturnIdentity();
            ResultJsonPayloadStorage.SaveObjectiveTestResultPayload(db, id, ResultJsonPayloadStorage.Compress("\"A\""));
        }

        var store = new ResultStatisticsDataStore(database.Path, readOnly: true);
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int committedWrites = 0;
        var writer = Task.Factory.StartNew(() =>
        {
            using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL;";
            command.ExecuteNonQuery();
            command.CommandText = "UPDATE ObjectiveTestResultRecord SET SN = @sn, ObjectiveTestResultJsonGzip = @gzip WHERE Id = @id;";
            command.Parameters.AddWithValue("@id", id);
            SqliteParameter sn = command.Parameters.Add("@sn", SqliteType.Text);
            SqliteParameter gzip = command.Parameters.Add("@gzip", SqliteType.Blob);
            byte[] bodyA = ResultJsonPayloadStorage.Compress("\"A\"")!;
            byte[] bodyB = ResultJsonPayloadStorage.Compress("\"B\"")!;
            while (!stop.Token.IsCancellationRequested)
            {
                bool writeB = committedWrites % 2 == 0;
                sn.Value = writeB ? "B" : "A";
                gzip.Value = writeB ? bodyB : bodyA;
                command.ExecuteNonQuery();
                if (Interlocked.Increment(ref committedWrites) == 1)
                    ready.SetResult();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int initialWrites = Volatile.Read(ref committedWrites);
            for (int read = 0; read < 96; read++)
            {
                ObjectiveTestResultRecord record = Assert.IsType<ObjectiveTestResultRecord>(store.GetRecord(id));
                Assert.Equal($"\"{record.SN}\"", record.ObjectiveTestResultJson);
            }
            Assert.True(Volatile.Read(ref committedWrites) > initialWrites);
        }
        finally
        {
            stop.Cancel();
            await writer;
        }
    }

    [Fact]
    public void LegacyMigrationClearsOldFieldsAndCanBeRepeated()
    {
        using var database = new TemporaryPayloadDatabase();
        string viewJson = $"{{\"name\":\"legacy-view\",\"data\":\"{new string('V', 2_000_000)}\"}}";
        string objectiveJson = $"{{\"name\":\"legacy-objective\",\"data\":\"{new string('O', 1_000_000)}\"}}";
        database.CreateLegacySchema();
        database.InsertLegacyRow("ARVRReuslt", 1, "ViewResultJson", viewJson);
        database.InsertLegacyRow("ARVRReuslt", 2, "ViewResultJson", string.Empty);
        database.InsertLegacyRow("ObjectiveTestResultRecord", 1, "ObjectiveTestResultJson", objectiveJson);
        long beforeBytes = new FileInfo(database.Path).Length;

        Assert.True(LegacyResultJsonMigration.HasPendingMigration(database.Path));

        LegacyResultJsonMigrationReport first = LegacyResultJsonMigration.Execute(database.Path);

        Assert.Equal(1, first.ViewResultRowsMigrated);
        Assert.Equal(1, first.ObjectiveResultRowsMigrated);
        Assert.False(first.ViewFileNameMadeNullable);
        Assert.Equal("ok", first.IntegrityCheck);
        Assert.True(first.AfterBytes < beforeBytes);
        Assert.Equal(0L, database.ExecuteScalarInt64("SELECT COUNT(*) FROM \"ARVRReuslt\" WHERE \"ViewResultJson\" IS NOT NULL;"));
        Assert.Equal(0L, database.ExecuteScalarInt64("SELECT COUNT(*) FROM \"ObjectiveTestResultRecord\" WHERE \"ObjectiveTestResultJson\" IS NOT NULL;"));
        Assert.Equal(viewJson, database.LoadGzip("ARVRReuslt", ResultJsonPayloadStorage.ViewResultColumnName, 1));
        Assert.Equal(objectiveJson, database.LoadGzip("ObjectiveTestResultRecord", ResultJsonPayloadStorage.ObjectiveResultColumnName, 1));
        Assert.Equal("BLOB", database.QueryColumns("ARVRReuslt")[ResultJsonPayloadStorage.ViewResultColumnName]);
        Assert.Equal("BLOB", database.QueryColumns("ObjectiveTestResultRecord")[ResultJsonPayloadStorage.ObjectiveResultColumnName]);
        Assert.False(LegacyResultJsonMigration.HasPendingMigration(database.Path));

        // Simulate the first normal application start after migrating a field database.
        var restartedStore = new ResultStatisticsDataStore(database.Path);
        restartedStore.InitializeSchema();
        Assert.Equal(viewJson, restartedStore.LoadViewResultJson(new ProjectARVRReuslt { Id = 1 }));
        Assert.Equal(objectiveJson, Assert.Single(restartedStore.GetRecords([1])).ObjectiveTestResultJson);
        Assert.Equal(0L, database.ExecuteScalarInt64("SELECT COUNT(*) FROM \"ARVRReuslt\" WHERE \"ViewResultJson\" IS NOT NULL;"));
        Assert.Equal(0L, database.ExecuteScalarInt64("SELECT COUNT(*) FROM \"ObjectiveTestResultRecord\" WHERE \"ObjectiveTestResultJson\" IS NOT NULL;"));

        LegacyResultJsonMigrationReport second = LegacyResultJsonMigration.Execute(database.Path);

        Assert.Equal(0, second.ViewResultRowsMigrated);
        Assert.Equal(0, second.ObjectiveResultRowsMigrated);
        Assert.False(second.ViewFileNameMadeNullable);
        Assert.Equal("ok", second.IntegrityCheck);
        Assert.Equal(0L, database.ExecuteScalarInt64("PRAGMA freelist_count;"));
    }

    [Fact]
    public void LegacyMigrationRevisitsRowsAddedBehindBothBatchCursors()
    {
        using var database = new TemporaryPayloadDatabase();
        database.CreateLegacySchema(includeCompressedColumns: true);
        const string legacy = """{"value":"pending"}""";
        const string late = """{"value":"written while migrating"}""";
        byte[] compressed = Assert.IsType<byte[]>(ResultJsonPayloadStorage.Compress(legacy));
        using (var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE ids(id) AS (VALUES(1) UNION ALL SELECT id+1 FROM ids WHERE id<501)
                INSERT INTO "ARVRReuslt" ("Id", "ViewResultJson") SELECT id, @legacy FROM ids;
                INSERT INTO "ARVRReuslt" ("Id", "ViewResultJson") VALUES (-2147483648, NULL), (2147483647, @legacy);

                WITH RECURSIVE ids(id) AS (VALUES(1) UNION ALL SELECT id+1 FROM ids WHERE id<501)
                INSERT INTO "ObjectiveTestResultRecord" ("Id", "ObjectiveTestResultJson", "ObjectiveTestResultJsonGzip")
                SELECT id, @legacy, @compressed FROM ids;
                INSERT INTO "ObjectiveTestResultRecord" ("Id", "ObjectiveTestResultJson", "ObjectiveTestResultJsonGzip")
                VALUES (-2147483648, NULL, @compressed), (2147483647, '', NULL);

                CREATE TRIGGER add_pending_behind_cursor AFTER UPDATE OF "ViewResultJson" ON "ARVRReuslt"
                WHEN NEW."Id"=501 AND OLD."ViewResultJson" IS NOT NULL AND NEW."ViewResultJson" IS NULL
                BEGIN
                    UPDATE "ARVRReuslt" SET "ViewResultJson"='{"value":"written while migrating"}' WHERE "Id"=-2147483648;
                END;
                CREATE TRIGGER add_residual_behind_cursor AFTER UPDATE OF "ObjectiveTestResultJson" ON "ObjectiveTestResultRecord"
                WHEN NEW."Id"=501 AND OLD."ObjectiveTestResultJson" IS NOT NULL AND NEW."ObjectiveTestResultJson" IS NULL
                BEGIN
                    UPDATE "ObjectiveTestResultRecord" SET "ObjectiveTestResultJson"=OLD."ObjectiveTestResultJson" WHERE "Id"=-2147483648;
                END;
                """;
            command.Parameters.AddWithValue("@legacy", legacy);
            command.Parameters.AddWithValue("@compressed", compressed);
            command.ExecuteNonQuery();
        }

        LegacyResultJsonMigrationReport report = LegacyResultJsonMigration.Execute(database.Path);

        Assert.Equal(503, report.ViewResultRowsMigrated);
        Assert.Equal(0, report.ViewResidualRowsCleared);
        Assert.Equal(0, report.ObjectiveResultRowsMigrated);
        Assert.Equal(503, report.ObjectiveResidualRowsCleared);
        Assert.Equal("ok", report.IntegrityCheck);
        Assert.Equal(late, database.LoadGzip("ARVRReuslt", ResultJsonPayloadStorage.ViewResultColumnName, int.MinValue));
        Assert.Equal(legacy, database.LoadGzip("ARVRReuslt", ResultJsonPayloadStorage.ViewResultColumnName, int.MaxValue));
        Assert.Equal(legacy, database.LoadGzip("ObjectiveTestResultRecord", ResultJsonPayloadStorage.ObjectiveResultColumnName, int.MinValue));
        Assert.Null(database.LoadGzip("ObjectiveTestResultRecord", ResultJsonPayloadStorage.ObjectiveResultColumnName, int.MaxValue));
        Assert.False(LegacyResultJsonMigration.HasPendingMigration(database.Path));

        LegacyResultJsonMigrationReport repeated = LegacyResultJsonMigration.Execute(database.Path);
        Assert.Equal(0, repeated.ViewResultRowsMigrated);
        Assert.Equal(0, repeated.ObjectiveResidualRowsCleared);
        Assert.Equal("ok", repeated.IntegrityCheck);
    }

    [Fact]
    public void LegacyMigrationMakesFileNameNullableAndPreservesRowsIndexesAndIdentity()
    {
        using var database = new TemporaryPayloadDatabase();
        const string json = "{\"name\":\"legacy-not-null\"}";
        database.CreateLegacySchemaWithRequiredFileName();
        database.InsertLegacyResultWithFileName(7, "legacy.png", json, "keep-this-value");

        Assert.True(LegacyResultJsonMigration.HasPendingMigration(database.Path));

        LegacyResultJsonMigrationReport first = LegacyResultJsonMigration.Execute(database.Path);

        Assert.True(first.ViewFileNameMadeNullable);
        Assert.False(database.IsColumnNotNull("ARVRReuslt", "FileName"));
        Assert.Equal("legacy.png", database.ExecuteScalarString("SELECT \"FileName\" FROM \"ARVRReuslt\" WHERE \"Id\" = 7;"));
        Assert.Equal("keep-this-value", database.ExecuteScalarString("SELECT \"CustomField\" FROM \"ARVRReuslt\" WHERE \"Id\" = 7;"));
        Assert.Equal(json, database.LoadGzip("ARVRReuslt", ResultJsonPayloadStorage.ViewResultColumnName, 7));
        Assert.True(database.IndexExists("IX_ARVRReuslt_CustomField"));
        Assert.Equal(8, database.InsertNullFileNameRow());
        Assert.False(LegacyResultJsonMigration.HasPendingMigration(database.Path));

        LegacyResultJsonMigrationReport second = LegacyResultJsonMigration.Execute(database.Path);

        Assert.False(second.ViewFileNameMadeNullable);
        Assert.False(database.IsColumnNotNull("ARVRReuslt", "FileName"));
        Assert.Equal("ok", second.IntegrityCheck);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyMigrationDoesNotReusePreviouslyDeletedResultId(bool hasSurvivingRows)
    {
        using var database = new TemporaryPayloadDatabase();
        database.CreateLegacySchemaWithRequiredFileName();
        if (hasSurvivingRows)
            database.InsertLegacyResultWithFileName(7, "keep.png", "{}", "surviving");
        database.InsertLegacyResultWithFileName(100, "deleted.png", "{}", "deleted");
        Assert.Equal(100, database.ExecuteScalarInt64("""DELETE FROM "ARVRReuslt" WHERE "Id" = 100 RETURNING "Id";"""));

        LegacyResultJsonMigrationReport report = LegacyResultJsonMigration.Execute(database.Path);

        Assert.True(report.ViewFileNameMadeNullable);
        Assert.Equal(101, database.InsertNullFileNameRow());
    }

    [Fact]
    public void LegacyMigrationVerifiesExistingCompressedPayloadBeforeClearingResidualText()
    {
        using var database = new TemporaryPayloadDatabase();
        const string json = "{\"name\":\"resume-after-interruption\"}";
        database.CreateLegacySchema(includeCompressedColumns: true);
        database.InsertLegacyRow(
            "ARVRReuslt",
            1,
            "ViewResultJson",
            json,
            ResultJsonPayloadStorage.ViewResultColumnName,
            ResultJsonPayloadStorage.Compress(json));

        LegacyResultJsonMigrationReport report = LegacyResultJsonMigration.Execute(database.Path);

        Assert.Equal(0, report.ViewResultRowsMigrated);
        Assert.Equal(1, report.ViewResidualRowsCleared);
        Assert.Equal(json, database.LoadGzip("ARVRReuslt", ResultJsonPayloadStorage.ViewResultColumnName, 1));
        Assert.Equal(0L, database.ExecuteScalarInt64("SELECT COUNT(*) FROM \"ARVRReuslt\" WHERE \"ViewResultJson\" IS NOT NULL;"));
    }

    [Theory]
    [InlineData("mismatch")]
    [InlineData("corrupt")]
    public void LegacyMigrationKeepsOldTextWhenExistingCompressedPayloadIsInvalid(string payloadKind)
    {
        using var database = new TemporaryPayloadDatabase();
        const string json = "{\"name\":\"only-valid-copy\"}";
        byte[] payload = payloadKind == "mismatch"
            ? Assert.IsType<byte[]>(ResultJsonPayloadStorage.Compress("{\"name\":\"different\"}"))
            : [1, 2, 3, 4];
        database.CreateLegacySchema(includeCompressedColumns: true);
        database.InsertLegacyRow(
            "ARVRReuslt",
            1,
            "ViewResultJson",
            json,
            ResultJsonPayloadStorage.ViewResultColumnName,
            payload);

        Assert.Throws<InvalidDataException>(() => LegacyResultJsonMigration.Execute(database.Path));

        Assert.Equal(json, database.ExecuteScalarString("SELECT \"ViewResultJson\" FROM \"ARVRReuslt\" WHERE \"Id\" = 1;"));
        Assert.Equal("ok", database.ExecuteScalarString("PRAGMA quick_check;"));
    }

    internal sealed class TemporaryPayloadDatabase : IDisposable
    {
        private readonly string _directory;

        public TemporaryPayloadDatabase()
        {
            _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ProjectARVRPro.Payload.{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            Path = System.IO.Path.Combine(_directory, "payload.db");
        }

        public string Path { get; }

        public SqlSugarClient CreateClient()
        {
            return new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={Path};Pooling=False",
                DbType = SqlSugar.DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute,
            });
        }

        public Dictionary<string, string> QueryColumns(string tableName)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{tableName}\");";
            using SqliteDataReader reader = command.ExecuteReader();
            var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
                columns[reader.GetString(1)] = reader.GetString(2).ToUpperInvariant();
            return columns;
        }

        public void CreateLegacySchema(bool includeCompressedColumns = false)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            string viewCompressedColumn = includeCompressedColumns
                ? $", \"{ResultJsonPayloadStorage.ViewResultColumnName}\" BLOB NULL"
                : string.Empty;
            string objectiveCompressedColumn = includeCompressedColumns
                ? $", \"{ResultJsonPayloadStorage.ObjectiveResultColumnName}\" BLOB NULL"
                : string.Empty;
            command.CommandText = $"""
                CREATE TABLE "ARVRReuslt"
                (
                    "Id" INTEGER PRIMARY KEY AUTOINCREMENT,
                    "ViewResultJson" TEXT NULL{viewCompressedColumn}
                );
                CREATE TABLE "ObjectiveTestResultRecord"
                (
                    "Id" INTEGER PRIMARY KEY AUTOINCREMENT,
                    "ObjectiveTestResultJson" TEXT NULL{objectiveCompressedColumn}
                );
                """;
            command.ExecuteNonQuery();
        }

        public void CreateLegacySchemaWithRequiredFileName()
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE "ARVRReuslt"
                (
                    "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    "FileName" varchar(255) NOT NULL,
                    "ViewResultJson" TEXT NULL,
                    "CustomField" TEXT NULL
                );
                CREATE INDEX "IX_ARVRReuslt_CustomField" ON "ARVRReuslt" ("CustomField");
                CREATE TABLE "ObjectiveTestResultRecord"
                (
                    "Id" INTEGER PRIMARY KEY AUTOINCREMENT,
                    "ObjectiveTestResultJson" TEXT NULL
                );
                """;
            command.ExecuteNonQuery();
        }

        public void InsertLegacyResultWithFileName(int id, string fileName, string json, string customField)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO \"ARVRReuslt\" (\"Id\", \"FileName\", \"ViewResultJson\", \"CustomField\") " +
                "VALUES ($id, $fileName, $json, $customField);";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$fileName", fileName);
            command.Parameters.AddWithValue("$json", json);
            command.Parameters.AddWithValue("$customField", customField);
            command.ExecuteNonQuery();
        }

        public bool IsColumnNotNull(string tableName, string columnName)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{tableName}\");";
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                    return reader.GetInt32(3) != 0;
            }
            throw new InvalidOperationException($"未找到 {tableName}.{columnName}。");
        }

        public bool IndexExists(string indexName)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = $name;";
            command.Parameters.AddWithValue("$name", indexName);
            return Convert.ToInt64(command.ExecuteScalar()) == 1;
        }

        public int InsertNullFileNameRow()
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO \"ARVRReuslt\" (\"FileName\", \"ViewResultJson\", \"CustomField\") " +
                "VALUES (NULL, NULL, 'new-row'); SELECT last_insert_rowid();";
            return Convert.ToInt32(command.ExecuteScalar());
        }

        public void InsertLegacyRow(
            string tableName,
            int id,
            string legacyColumn,
            string legacyJson,
            string? gzipColumn = null,
            byte[]? gzipPayload = null)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            string gzipSql = gzipColumn == null ? string.Empty : $", \"{gzipColumn}\"";
            string gzipValueSql = gzipColumn == null ? string.Empty : ", $gzip";
            command.CommandText =
                $"INSERT INTO \"{tableName}\" (\"Id\", \"{legacyColumn}\"{gzipSql}) VALUES ($id, $legacy{gzipValueSql});";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$legacy", legacyJson);
            if (gzipColumn != null)
                command.Parameters.Add("$gzip", SqliteType.Blob).Value = gzipPayload ?? (object)DBNull.Value;
            command.ExecuteNonQuery();
        }

        public string? LoadGzip(string tableName, string columnName, int id)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"SELECT \"{columnName}\" FROM \"{tableName}\" WHERE \"Id\" = $id;";
            command.Parameters.AddWithValue("$id", id);
            return ResultJsonPayloadStorage.Decompress(command.ExecuteScalar() as byte[]);
        }

        public string ExecuteScalarString(string sql)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(command.ExecuteScalar()) ?? string.Empty;
        }

        public long ExecuteScalarInt64(string sql)
        {
            using var connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (!Directory.Exists(_directory))
                return;
            TemporarySqliteFileCleanup.DeleteFiles([Path + "-wal", Path + "-shm", Path + "-journal", Path]);
            Directory.Delete(_directory);
        }

        private SqliteConnection OpenConnection()
        {
            var connection = new SqliteConnection($"Data Source={Path};Pooling=False");
            connection.Open();
            return connection;
        }
    }
}
