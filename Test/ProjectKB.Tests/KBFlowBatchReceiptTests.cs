using ColorVision.Engine;
using FlowEngineLib;
using ProjectKB.Modbus;
using SqlSugar;
using System.Collections.Specialized;
using System.IO;
using Xunit;

namespace ProjectKB.Tests;

public sealed class KBFlowBatchReceiptTests
{
    [Fact]
    public async Task CompletedRunKeepsItsTriggerStationAfterReconnectAndNextRunUsesNewStation()
    {
        var first = new ModbusTarget("station-a", 502, 11);
        var second = new ModbusTarget("station-b", 503, 22);
        var writes = new List<(ModbusTarget Target, ushort Value)>();
        var control = new ModbusControl((target, _) => Task.FromResult<ushort[]>(target == first ? [1] : [0]),
            publish => publish(), _ => Task.CompletedTask, (target, value) =>
            {
                writes.Add((target, value));
                return Task.CompletedTask;
            }, () => first);
        ModbusStation? triggerStation = null;
        control.StatusChanged += (sender, _) =>
        {
            if (sender is ModbusControl source && source.CurrentValue == 1)
                triggerStation = source.CaptureStation();
        };

        Assert.True(await control.ConnectToAsync(first));
        Assert.Equal(first, Assert.IsType<ModbusStation>(triggerStation).Target);

        using var databases = new TestDatabases();
        var firstBatch = new MeasureBatchModel { Code = "first-run", Name = "same-serial" };
        databases.Insert("first", firstBatch);
        var firstReceipt = new KBFlowBatchReceipt(firstBatch, databases.Capture("first"), station: triggerStation);
        Assert.True(await control.ConnectToAsync(second));

        Assert.False(firstReceipt.TryClaimCompletion("different-run"));
        Assert.Empty(writes);
        Assert.True(firstReceipt.TryClaimCompletion(firstBatch.Code));
        Assert.True(await Assert.IsType<ModbusStation>(firstReceipt.Station).WriteAsync(0));
        Assert.False(firstReceipt.TryClaimCompletion(firstBatch.Code));
        Assert.Equal((first, (ushort)0), Assert.Single(writes));

        var nextBatch = new MeasureBatchModel { Code = "next-run", Name = "same-serial" };
        databases.Insert("second", nextBatch);
        var nextReceipt = new KBFlowBatchReceipt(nextBatch, databases.Capture("second"), station: control.CaptureStation());
        Assert.False(nextReceipt.TryClaimCompletion(firstBatch.Code));
        Assert.True(nextReceipt.TryClaimCompletion(nextBatch.Code));
        Assert.True(await Assert.IsType<ModbusStation>(nextReceipt.Station).WriteAsync(0));
        Assert.Equal([(first, (ushort)0), (second, (ushort)0)], writes);
    }

    [Fact]
    public void TerminalWriteUsesTheInsertedDatabaseEvenWhenTheActiveDatabaseChanges()
    {
        using var databases = new TestDatabases();
        var original = new MeasureBatchModel { Code = "flow-a", Name = "SN-A", TId = 21 };
        var unrelated = new MeasureBatchModel { Code = "flow-b", Name = "SN-B", TId = 42 };
        databases.Insert("a", original);
        databases.Insert("b", unrelated);
        Assert.Equal(original.Id, unrelated.Id);

        string active = "a";
        var receipt = new KBFlowBatchReceipt(original, databases.Capture(active));
        active = "b";
        using (var db = databases.Capture("a")())
        {
            db.Updateable<MeasureBatchModel>()
                .SetColumns(row => new MeasureBatchModel { ArchiveStatus = ArchiveStatus.Archived })
                .Where(row => row.Id == original.Id)
                .ExecuteCommand();
        }

        receipt.WriteOutcome(FlowStatus.Completed, 1200, "measurement complete");

        var completed = databases.Read("a", original.Id);
        Assert.Equal(FlowStatus.Completed, completed.FlowStatus);
        Assert.Equal(1200, completed.TotalTime);
        Assert.Equal("measurement complete", completed.Result);
        Assert.Equal(ArchiveStatus.Archived, completed.ArchiveStatus);
        Assert.Equal(21, completed.TId);
        var untouched = databases.Read(active, unrelated.Id);
        Assert.Equal("flow-b", untouched.Code);
        Assert.Equal("SN-B", untouched.Name);
        Assert.Equal(42, untouched.TId);
        Assert.Equal(FlowStatus.Ready, untouched.FlowStatus);
        Assert.Equal(0, untouched.TotalTime);
        Assert.Null(untouched.Result);
    }

    [Fact]
    public void TerminalWriteDoesNotTargetAnIdenticalIdWithADifferentBatchCode()
    {
        using var databases = new TestDatabases();
        var existing = new MeasureBatchModel { Code = "existing-code", Name = "Existing SN" };
        databases.Insert("a", existing);
        var mismatched = new MeasureBatchModel { Id = existing.Id, Code = "different-code" };
        var receipt = new KBFlowBatchReceipt(mismatched, databases.Capture("a"));

        Assert.Throws<InvalidOperationException>(() => receipt.WriteOutcome(FlowStatus.Failed, 1, "unexpected"));

        var untouched = databases.Read("a", existing.Id);
        Assert.Equal("existing-code", untouched.Code);
        Assert.Equal(FlowStatus.Ready, untouched.FlowStatus);
        Assert.Null(untouched.Result);
    }

    [Theory]
    [InlineData("rejected", "FlowStartRejected")]
    [InlineData("faulted", "Bound database changed before dispatch")]
    [InlineData("threw", "Flow diagnostics are already recording another run")]
    public async Task CapturedBatchStartRejectionOrExceptionCompletesTheOwnedRunOnce(string startMode, string failureReason)
    {
        using var databases = new TestDatabases();
        var original = new MeasureBatchModel { Code = "owned-flow", Name = "SN-OWNED" };
        var unrelated = new MeasureBatchModel { Code = "other-flow", Name = "SN-OTHER" };
        databases.Insert("a", original);
        databases.Insert("b", unrelated);
        Assert.Equal(original.Id, unrelated.Id);
        var receipt = new KBFlowBatchReceipt(original, databases.Capture("a"));
        Assert.False(receipt.TryClaimCompletion("OWNED-FLOW"));
        var openHistory = databases.Capture("history");
        using var history = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, openHistory());
        var result = new KBItemMaster { BatchId = receipt.BatchId, Code = receipt.Code, SN = original.Name };

        bool timerStarted = false;
        var rejected = new FlowRunResult("start", receipt.Code, FlowStatus.Failed, 0, failureReason);
        var completion = await ProjectKBWindow.RunCapturedFlowAsync(receipt,
            () => startMode switch
            {
                "threw" => throw new InvalidOperationException(failureReason),
                "faulted" => Task.FromException<FlowEngineRun>(new InvalidOperationException(failureReason)),
                _ => Task.FromResult(new FlowEngineRun(false, Task.FromResult(rejected)))
            },
            () => timerStarted = true, CancellationToken.None);

        Assert.False(timerStarted);
        Assert.Equal(FlowStatus.Failed, completion.Status);
        Assert.Equal(failureReason, completion.Message);
        Assert.Equal(original.Code, completion.SerialNumber);
        Assert.True(receipt.TryClaimCompletion(completion.SerialNumber));
        receipt.WriteOutcome(completion.Status, 75, completion.Message);
        result.FlowStatus = completion.Status;
        result.Msg = completion.Message;
        history.Save(result);
        Assert.False(receipt.TryClaimCompletion(original.Code));
        var failed = databases.Read("a", original.Id);
        Assert.Equal(original.Name, failed.Name);
        Assert.Equal(FlowStatus.Failed, failed.FlowStatus);
        Assert.Equal(failureReason, failed.Result);
        Assert.Equal(FlowStatus.Ready, databases.Read("b", unrelated.Id).FlowStatus);
        using var historyDb = openHistory();
        var savedResult = Assert.Single(historyDb.Queryable<KBItemMaster>().ToList());
        Assert.Equal(original.Id, savedResult.BatchId);
        Assert.Equal(original.Code, savedResult.Code);
        Assert.Equal(original.Name, savedResult.SN);
        Assert.Equal(FlowStatus.Failed, savedResult.FlowStatus);
        Assert.Equal(failureReason, savedResult.Msg);
    }

    [Fact]
    public async Task ClosingDuringCapturedBatchStartDoesNotReportAnExecutionFailure()
    {
        using var databases = new TestDatabases();
        var batch = new MeasureBatchModel { Code = "closing-flow", Name = "SN-CLOSING" };
        databases.Insert("a", batch);
        var receipt = new KBFlowBatchReceipt(batch, databases.Capture("a"));
        using CancellationTokenSource lifetime = new();
        bool timerStarted = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProjectKBWindow.RunCapturedFlowAsync(receipt,
            () =>
            {
                lifetime.Cancel();
                return Task.FromCanceled<FlowEngineRun>(lifetime.Token);
            },
            () => timerStarted = true, lifetime.Token));

        Assert.False(timerStarted);
        Assert.Equal(FlowStatus.Ready, databases.Read("a", batch.Id).FlowStatus);
    }

    [Theory]
    [InlineData(true, FlowStatus.Completed)]
    [InlineData(true, FlowStatus.OverTime)]
    [InlineData(false, FlowStatus.Canceled)]
    public async Task ImmediateTerminalResultSkipsTimerAndRetainsEngineOutcome(bool started, FlowStatus status)
    {
        var receipt = new KBFlowBatchReceipt(new MeasureBatchModel { Id = 1, Code = "instant" }, () => throw new InvalidOperationException());
        var terminal = new FlowRunResult("start", receipt.Code, status, 42, "engine outcome");
        bool timerStarted = false;

        var result = await ProjectKBWindow.RunCapturedFlowAsync(receipt,
            () => Task.FromResult(new FlowEngineRun(started, Task.FromResult(terminal))),
            () => timerStarted = true, CancellationToken.None);

        Assert.False(timerStarted);
        Assert.Same(terminal, result);
        Assert.Equal(status, result.Status);
        Assert.Equal(status == FlowStatus.Completed, result.Succeeded);
        Assert.Equal(terminal.Message, result.Message);
        Assert.Equal(terminal.TotalTime, result.TotalTime);
        Assert.True(receipt.TryClaimCompletion(result.SerialNumber));
        Assert.False(receipt.TryClaimCompletion(result.SerialNumber));
    }

    [Fact]
    public async Task TimerFailureCannotReplaceAnAcceptedRunWithALocalFailure()
    {
        var receipt = new KBFlowBatchReceipt(new MeasureBatchModel { Id = 1, Code = "timer" }, () => throw new InvalidOperationException());
        var end = new TaskCompletionSource<FlowRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = ProjectKBWindow.RunCapturedFlowAsync(receipt, () => Task.FromResult(new FlowEngineRun(true, end.Task)),
            () => throw new InvalidOperationException("timer unavailable"), CancellationToken.None);

        Assert.False(running.IsCompleted);
        var terminal = new FlowRunResult("start", receipt.Code, FlowStatus.Canceled, 32, "engine canceled");
        end.SetResult(terminal);
        Assert.Same(terminal, await running.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ClosingWhileRunningIgnoresLateCompletionEvenWhenNextRunUsesTheSameCode()
    {
        var first = new KBFlowBatchReceipt(new MeasureBatchModel { Id = 1, Code = "shared" }, () => throw new InvalidOperationException());
        var next = new KBFlowBatchReceipt(new MeasureBatchModel { Id = 2, Code = "shared" }, () => throw new InvalidOperationException());
        using CancellationTokenSource lifetime = new();
        var oldEnd = new TaskCompletionSource<FlowRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextEnd = new TaskCompletionSource<FlowRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int timerStarts = 0;
        var oldTask = ProjectKBWindow.RunCapturedFlowAsync(first, () => Task.FromResult(new FlowEngineRun(true, oldEnd.Task)),
            () => timerStarts++, lifetime.Token);
        Assert.False(oldTask.IsCompleted);
        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldTask.WaitAsync(TimeSpan.FromSeconds(5)));

        var nextTask = ProjectKBWindow.RunCapturedFlowAsync(next, () => Task.FromResult(new FlowEngineRun(true, nextEnd.Task)),
            () => timerStarts++, CancellationToken.None);
        oldEnd.SetResult(new FlowRunResult("start", first.Code, FlowStatus.Failed, 17, "late failure"));
        Assert.False(nextTask.IsCompleted);
        nextEnd.SetResult(new FlowRunResult("start", next.Code, FlowStatus.Completed, 32, "new outcome"));
        var result = await nextTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, timerStarts);
        Assert.Equal(FlowStatus.Completed, result.Status);
        Assert.Equal("new outcome", result.Message);
        Assert.True(next.TryClaimCompletion(result.SerialNumber));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedHistoryInsertStillFinalizesTheBoundBatchAndRetriesOnce(bool storageRecovers)
    {
        const string failure = "Camera execution failed";
        using var databases = new TestDatabases();
        var batch = new MeasureBatchModel { Code = "failure-flow", Name = "SN-FAILED" };
        databases.Insert("batch", batch);
        var receipt = new KBFlowBatchReceipt(batch, databases.Capture("batch"));
        var openHistory = databases.Capture("history");
        using var history = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, openHistory());
        using var historyDb = openHistory();
        historyDb.Ado.ExecuteCommand("""
            CREATE TRIGGER reject_history_insert BEFORE INSERT ON "KBItemMaster"
            BEGIN
                SELECT RAISE(ABORT, 'local KB history insert rejected');
            END;
            """);

        var failedResult = new KBItemMaster
        {
            BatchId = receipt.BatchId, Code = receipt.Code, SN = batch.Name,
            FlowStatus = FlowStatus.Failed, Msg = failure,
        };
        int writes = 0;
        int finalizations = 0;

        Exception? historyError = await ProjectKBWindow.SaveFailedFlowHistoryAndFinalizeAsync(
            () =>
            {
                writes++;
                history.Save(failedResult);
            },
            () =>
            {
                finalizations++;
                Assert.Equal(1, writes);
                Assert.Equal(0, failedResult.Id);
                receipt.WriteOutcome(FlowStatus.Failed, 125, failure);
                if (storageRecovers)
                    historyDb.Ado.ExecuteCommand("DROP TRIGGER reject_history_insert;");
                return Task.CompletedTask;
            });

        Assert.Equal(1, finalizations);
        Assert.Equal(2, writes);
        var terminalBatch = databases.Read("batch", batch.Id);
        Assert.Equal(FlowStatus.Failed, terminalBatch.FlowStatus);
        Assert.Equal(failure, terminalBatch.Result);
        Assert.Equal(125, terminalBatch.TotalTime);

        var historyRows = historyDb.Queryable<KBItemMaster>().ToList();
        if (storageRecovers)
        {
            Assert.Null(historyError);
            var saved = Assert.Single(historyRows);
            Assert.Equal(batch.Code, saved.Code);
            Assert.Equal(batch.Name, saved.SN);
            Assert.Equal(FlowStatus.Failed, saved.FlowStatus);
            Assert.Equal(failure, saved.Msg);
        }
        else
        {
            Assert.NotNull(historyError);
            Assert.Contains("local KB history insert rejected", historyError.ToString());
            Assert.Empty(historyRows);
        }
    }

    [Fact]
    public void ResultProcessingFailureIsReportedEvenWhenLocalHistoryCannotBeWritten()
    {
        const string reason = "Missing valid luminance from POI_Y";
        using var databases = new TestDatabases();
        var originalBatch = new MeasureBatchModel { Code = "completed-engine-flow", Name = "SN-A", FlowStatus = FlowStatus.Completed };
        databases.Insert("batch", originalBatch);
        var attempt = new KBItemMaster { BatchId = originalBatch.Id, Code = originalBatch.Code, SN = originalBatch.Name, Result = true };
        using var history = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, databases.Capture("history")());
        using var historyDb = databases.Capture("history")();
        historyDb.Ado.ExecuteCommand("""
            CREATE TRIGGER reject_result_processing_history BEFORE INSERT ON "KBItemMaster"
            BEGIN
                SELECT RAISE(ABORT, 'KB processing failure history rejected');
            END;
            """);

        string? shownReason = null;
        Exception? historyError = ProjectKBWindow.PublishResultProcessingFailure(attempt, reason, value => shownReason = value, Save);

        Assert.Equal(reason, shownReason);
        Assert.NotNull(historyError);
        Assert.Contains("KB processing failure history rejected", historyError.ToString());
        Assert.Equal(0, attempt.Id);
        Assert.Empty(historyDb.Queryable<KBItemMaster>().ToList());

        historyDb.Ado.ExecuteCommand("DROP TRIGGER reject_result_processing_history;");
        Assert.Null(ProjectKBWindow.PublishResultProcessingFailure(attempt, reason, value => shownReason = value, Save));

        var saved = Assert.Single(historyDb.Queryable<KBItemMaster>().ToList());
        Assert.Equal(originalBatch.Id, saved.BatchId);
        Assert.Equal(FlowStatus.Failed, saved.FlowStatus);
        Assert.Equal(reason, saved.Msg);
        Assert.Equal(FlowStatus.Completed, databases.Read("batch", originalBatch.Id).FlowStatus);

        void Save(KBItemMaster item)
        {
            Assert.Equal(reason, shownReason);
            Assert.Equal(FlowStatus.Failed, item.FlowStatus);
            Assert.False(item.Result);
            Assert.Equal(reason, item.Msg);
            history.Save(item, readMeasureResults: _ => []);
        }
    }

    [Fact]
    public void PreprocessingFailureIsRecordedOnceAsAnExecutionFailureWithoutABatch()
    {
        const string reason = "PreProcessFailed";
        using var databases = new TestDatabases();
        var store = new KBProductionDataStore(databases.GetPath("history"));
        DateTime now = new(2026, 11, 28, 9, 0, 0);
        using var history = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, databases.Capture("history")());
        var attempt = new KBItemMaster
        {
            Code = "preprocess-attempt", SN = "SN-REJECTED", Model = "MODEL-A", CreateTime = now,
            ProductionSessionId = store.EnsureCurrentSession(new Summary(), "MODEL-A", now),
            RecipeSnapshot = KBRecipeSnapshot.Capture("MODEL-A", new KBRecipeConfig()),
        };

        using var db = databases.Capture("history")();
        db.Ado.ExecuteCommand("""
            CREATE TRIGGER reject_preprocess_history BEFORE INSERT ON "KBItemMaster"
            BEGIN
                SELECT RAISE(ABORT, 'local KB preprocessing history rejected');
            END;
            """);
        Exception? historyError = ProjectKBWindow.SavePreprocessingFailure(attempt, history, reason);
        Assert.NotNull(historyError);
        Assert.Contains("local KB preprocessing history rejected", historyError.ToString());
        Assert.Equal(reason, attempt.Msg);
        Assert.Equal(0, attempt.Id);
        Assert.Empty(db.Queryable<KBItemMaster>().ToList());

        db.Ado.ExecuteCommand("DROP TRIGGER reject_preprocess_history;");
        Assert.Null(ProjectKBWindow.SavePreprocessingFailure(attempt, history, reason));
        var saved = Assert.Single(db.Queryable<KBItemMaster>().ToList());
        Assert.Equal(0, saved.BatchId);
        Assert.Equal(attempt.Code, saved.Code);
        Assert.Equal(attempt.ProductionSessionId, saved.ProductionSessionId);
        history.LoadResultPayload(saved);
        Assert.Empty(saved.Items);
        Assert.Equal(attempt.Model, saved.RecipeSnapshot?.RecipeName);

        KBProductionQuery Query(bool? result = null) => new()
        {
            From = now.Date, ToExclusive = now.Date.AddDays(1), Model = attempt.Model, SN = attempt.SN, Result = result,
        };
        KBProductionStatisticsPage page = store.QueryStatisticsPage(Query(), now);
        Assert.Equal(1, page.Statistics.TotalRuns);
        Assert.Equal(1, page.Statistics.ExecutionFailureCount);
        Assert.Equal(0, page.Statistics.ProductionCount);
        Assert.Equal(1, Assert.Single(page.Statistics.SessionRows).ExecutionFailureCount);
        var row = Assert.Single(page.Records);
        Assert.Equal(FlowStatus.Failed, row.FlowStatus);
        Assert.Equal(reason, row.Msg);
        Assert.Empty(row.ResultText);
        Assert.Empty(store.QueryStatisticsPage(Query(true), now).Records);
        Assert.Empty(store.QueryStatisticsPage(Query(false), now).Records);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void CompletedResultDistinguishesRejectedHistoryFromFailureAfterCommit(bool rejectWrite, bool productPassed)
    {
        using var databases = new TestDatabases();
        var originalBatch = new MeasureBatchModel { Code = "measured-keyboard", Name = "SN-MEASURED", FlowStatus = FlowStatus.Completed };
        databases.Insert("batch", originalBatch);
        var attempt = new KBItemMaster
        {
            BatchId = originalBatch.Id, Code = originalBatch.Code, SN = originalBatch.Name, Model = "MODEL-A",
            FlowStatus = FlowStatus.Completed, Result = productPassed, Items = [new KBItem { Name = "A", Lv = 5 }],
        };
        using var history = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, databases.Capture("history")());
        using var historyDb = databases.Capture("history")();
        const string writeError = "KB completed history rejected";
        const string viewError = "KB committed result list failed";
        if (rejectWrite)
        {
            historyDb.Ado.ExecuteCommand("""
                CREATE TRIGGER reject_completed_history BEFORE INSERT ON "KBItemMaster"
                BEGIN
                    SELECT RAISE(ABORT, 'KB completed history rejected');
                END;
                """);
        }
        else
        {
            history.ViewResluts.CollectionChanged += (_, _) => throw new InvalidOperationException(viewError);
        }

        KBResultHistorySaveFailure? failure = history.SaveCompletedResult(attempt, _ => []);

        Assert.NotNull(failure);
        Assert.Equal(!rejectWrite, failure.RecordCommitted);
        Assert.Contains(rejectWrite ? writeError : viewError, failure.Error.ToString());
        Assert.Equal(FlowStatus.Completed, attempt.FlowStatus);
        Assert.Equal(productPassed, attempt.Result);
        Assert.Equal(FlowStatus.Completed, databases.Read("batch", originalBatch.Id).FlowStatus);

        var rows = historyDb.Queryable<KBItemMaster>().ToList();
        if (rejectWrite)
        {
            Assert.Equal(0, attempt.Id);
            Assert.Empty(rows);
            Assert.Empty(history.ViewResluts);
        }
        else
        {
            var saved = Assert.Single(rows);
            Assert.Equal(attempt.Id, saved.Id);
            Assert.Equal(originalBatch.Id, saved.BatchId);
            Assert.Equal(FlowStatus.Completed, saved.FlowStatus);
            Assert.Equal(productPassed, saved.Result);
            history.LoadResultPayload(saved);
            Assert.Equal(5, Assert.Single(saved.Items).Lv);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IgnoredMeasurementPayloadUpdateRollsBackLocalHistoryAndCanBeRetried(bool updateExisting)
    {
        using var databases = new TestDatabases();
        using var history = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false, OrderByType = OrderByType.Desc }, databases.Capture("history")());
        using var historyDb = databases.Capture("history")();
        KBItemMaster previous = CreateResult(3, passed: true);
        byte[][]? previousPayloads = null;
        int previousIndex = 0;
        if (updateExisting)
        {
            Assert.Null(history.SaveCompletedResult(previous, _ => []));
            previousPayloads = ReadPayloads();
            KBItemMaster newer = CreateResult(7, passed: true);
            newer.SN = "SN-OTHER";
            Assert.Null(history.SaveCompletedResult(newer, _ => []));
            previousIndex = 1;
            Assert.Same(previous, history.ViewResluts[previousIndex]);
            history.ViewReslutsSelectedIndex = previousIndex;
            history.ViewResluts.CollectionChanged += (_, change) =>
            {
                // The WPF ListView clears its two-way selected index when the selected item is replaced.
                if (change.Action == NotifyCollectionChangedAction.Replace && change.OldStartingIndex == history.ViewReslutsSelectedIndex)
                    history.ViewReslutsSelectedIndex = -1;
            };
        }
        KBItemMaster attempt = CreateResult(5, passed: false);
        attempt.Id = previous.Id;
        historyDb.Ado.ExecuteCommand("""
            CREATE TRIGGER ignore_completed_payload BEFORE UPDATE OF ResultPayloadGzip ON KBItemMaster
            BEGIN
                SELECT RAISE(IGNORE);
            END;
            """);

        KBResultHistorySaveFailure? failure = history.SaveCompletedResult(attempt, _ => []);

        Assert.NotNull(failure);
        Assert.False(failure.RecordCommitted);
        Assert.Contains("0 行", failure.Error.Message, StringComparison.Ordinal);
        Assert.Equal(previous.Id, attempt.Id);
        Assert.Equal(FlowStatus.Completed, attempt.FlowStatus);
        Assert.False(attempt.Result);
        Assert.True(attempt.IsResultPayloadLoaded);
        if (updateExisting)
        {
            Assert.Same(previous, history.ViewResluts[previousIndex]);
            Assert.True(historyDb.Queryable<KBItemMaster>().Single(item => item.Id == previous.Id).Result);
            byte[][] actualPayloads = ReadPayloads();
            Assert.Equal(previousPayloads![0], actualPayloads[0]);
            Assert.Equal(previousPayloads[1], actualPayloads[1]);
        }
        else
        {
            Assert.Empty(history.ViewResluts);
            Assert.Empty(historyDb.Queryable<KBItemMaster>().ToList());
        }

        historyDb.Ado.ExecuteCommand("DROP TRIGGER ignore_completed_payload;");
        Assert.Null(history.SaveCompletedResult(attempt, _ => []));
        KBItemMaster saved = historyDb.Queryable<KBItemMaster>().Single(item => item.SN == attempt.SN);
        Assert.True(attempt.Id > 0);
        Assert.Equal(attempt.Id, saved.Id);
        Assert.False(saved.Result);
        history.LoadResultPayload(saved);
        Assert.Equal(5, Assert.Single(saved.Items).Lv);
        Assert.Equal(5, saved.RecipeSnapshot!.Recipe.MinKeyLv);
        Assert.Equal(updateExisting ? 2 : 1, history.ViewResluts.Count);
        Assert.Same(attempt, history.ViewResluts[previousIndex]);
        Assert.Same(attempt, Assert.Single(history.ViewResluts, item => item.Id == attempt.Id));
        if (updateExisting)
            Assert.Equal(previousIndex, history.ViewReslutsSelectedIndex);

        byte[][] ReadPayloads()
        {
            var row = historyDb.Ado.GetDataTable("SELECT ResultPayloadGzip, RecipeSnapshotGzip FROM KBItemMaster WHERE Id = @id;",
                new SugarParameter("@id", previous.Id)).Rows[0];
            return [(byte[])row[0], (byte[])row[1]];
        }

        static KBItemMaster CreateResult(double luminance, bool passed) => new()
        {
            SN = "SN-MEASURED", Model = "MODEL-A", FlowStatus = FlowStatus.Completed, Result = passed,
            IsResultPayloadLoaded = true,
            Items = [new KBItem { Name = "A", Lv = luminance, Lc = 0.1 }],
            RecipeSnapshot = KBRecipeSnapshot.Capture("MODEL-A", new KBRecipeConfig { MinKeyLv = luminance }),
        };
    }

    private sealed class TestDatabases : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-kb-batch-receipt-");

        internal string GetPath(string name) => Path.Combine(directory.FullName, $"{name}.db");

        internal Func<SqlSugarClient> Capture(string name)
        {
            string path = GetPath(name);
            return () => new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={path};Pooling=False",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
            });
        }

        internal void Insert(string name, MeasureBatchModel batch)
        {
            using var db = Capture(name)();
            db.CodeFirst.InitTables<MeasureBatchModel>();
            batch.Id = db.Insertable(batch).ExecuteReturnIdentity();
        }

        internal MeasureBatchModel Read(string name, int id)
        {
            using var db = Capture(name)();
            return db.Queryable<MeasureBatchModel>().Single(row => row.Id == id);
        }

        public void Dispose()
        {
            using var historyPool = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={GetPath("history")};Default Timeout=5");
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(historyPool);
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }
}
