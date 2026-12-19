using ColorVision.Engine.FlowProcessing.Diagnostics;
using FlowEngineLib;
using Microsoft.Data.Sqlite;
using SqlSugar;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class FlowExecutionRecoveryTests
{
    private static readonly DateTime ProcessStartUtc =
        new(2026, 7, 31, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void DeadSameMachineOwnerIsRecoveredAtomicallyAndOnlyOnce()
    {
        WithDatabase(db =>
        {
            var probe = new StubProcessProbe();
            FlowExecutionOwnerIdentity oldOwner =
                Owner("old-instance", "machine-a", 101, ProcessStartUtc);
            FlowExecutionOwnerIdentity currentOwner =
                Owner("current-instance", "machine-a", 202, ProcessStartUtc.AddHours(1));
            probe.Set(101, FlowOwnerProcessState.NotRunning);

            FlowRunRecord run = BeginRun(db, oldOwner, probe, "dead-run");
            FlowNodeAttempt openAttempt;
            using (var ownerJournal =
                new FlowExecutionJournal(db, oldOwner, probe))
            {
                openAttempt = ownerJournal.BeginAttempt(new FlowNodeAttempt
                {
                    RunRecordId = run.Id,
                    NodeId = "node-interrupted",
                    InvocationId = "invocation-interrupted",
                });
            }
            DateTime recoveredUtc = ProcessStartUtc.AddMinutes(10);
            using var recoveryJournal =
                new FlowExecutionJournal(db, currentOwner, probe);

            FlowRunRecoveryResult recovered =
                Assert.Single(recoveryJournal.RecoverAbandonedRuns(recoveredUtc));

            Assert.Equal(run.Id, recovered.Run.Id);
            Assert.Equal(FlowStatus.Failed, recovered.Run.Status);
            Assert.Equal(recoveredUtc, recovered.Run.CompletedTimeUtc);
            Assert.Equal(recoveredUtc, recovered.Run.RecoveredTimeUtc);
            Assert.Equal("OwnerProcessNotRunning", recovered.Run.RecoveryReason);
            Assert.Equal("RunRecovered", recovered.Event.EventType);
            Assert.Equal(1, recovered.Event.SequenceNo);
            Assert.Equal("ProcessInterrupted", recovered.Incident.Kind);
            FlowNodeAttempt interruptedAttempt =
                db.Queryable<FlowNodeAttempt>().InSingle(openAttempt.Id);
            Assert.Equal("Interrupted", interruptedAttempt.Outcome);
            Assert.Equal("ProcessInterrupted", interruptedAttempt.ErrorCode);
            Assert.Equal(recoveredUtc, interruptedAttempt.CompletedTimeUtc);

            Assert.Empty(recoveryJournal.RecoverAbandonedRuns(recoveredUtc.AddMinutes(1)));
            Assert.Equal(
                1,
                db.Queryable<FlowExecutionEvent>()
                    .Where(item => item.RunRecordId == run.Id)
                    .Count());
            Assert.Equal(
                1,
                db.Queryable<FlowIncident>()
                    .Where(item => item.RunRecordId == run.Id)
                    .Count());
        });
    }

    [Fact]
    public void LiveOrUnverifiableOwnerIsNeverRecovered()
    {
        WithDatabase(db =>
        {
            var probe = new StubProcessProbe();
            FlowExecutionOwnerIdentity liveOwner =
                Owner("live-instance", "machine-a", 301, ProcessStartUtc);
            FlowExecutionOwnerIdentity unknownOwner =
                Owner("unknown-instance", "machine-a", 302, ProcessStartUtc);
            FlowExecutionOwnerIdentity currentOwner =
                Owner("current-instance", "machine-a", 303, ProcessStartUtc.AddHours(1));
            probe.Set(301, FlowOwnerProcessState.Alive);
            probe.Set(302, FlowOwnerProcessState.Unknown);

            FlowRunRecord liveRun = BeginRun(db, liveOwner, probe, "live-run");
            FlowRunRecord unknownRun = BeginRun(db, unknownOwner, probe, "unknown-run");
            using var recoveryJournal =
                new FlowExecutionJournal(db, currentOwner, probe);

            Assert.Empty(recoveryJournal.RecoverAbandonedRuns());
            Assert.Equal(FlowStatus.Runing, LoadRun(db, liveRun.Id).Status);
            Assert.Equal(FlowStatus.Runing, LoadRun(db, unknownRun.Id).Status);
            Assert.Empty(db.Queryable<FlowExecutionEvent>().ToList());
            Assert.Empty(db.Queryable<FlowIncident>().ToList());
        });
    }

    [Fact]
    public void RecoveryFailureRollsBackOnlyConflictingRunAndContinues()
    {
        WithDatabase(db =>
        {
            var probe = new StubProcessProbe();
            FlowExecutionOwnerIdentity oldOwner =
                Owner("conflict-owner", "machine-a", 451, ProcessStartUtc);
            FlowExecutionOwnerIdentity currentOwner =
                Owner("current-instance", "machine-a", 452, ProcessStartUtc.AddHours(1));
            probe.Set(451, FlowOwnerProcessState.NotRunning);

            FlowRunRecord run = BeginRun(db, oldOwner, probe, "conflict-run");
            FlowRunRecord healthyRun =
                BeginRun(db, oldOwner, probe, "healthy-run");
            using (var seedJournal =
                new FlowExecutionJournal(db, oldOwner, probe))
            {
                seedJournal.AppendEvent(new FlowExecutionEvent
                {
                    RunRecordId = run.Id,
                    EventKey = "run-recovered",
                    EventType = "ConflictingEvent",
                });
            }

            using var recoveryJournal =
                new FlowExecutionJournal(db, currentOwner, probe);
            FlowRunRecoveryResult recovered =
                Assert.Single(recoveryJournal.RecoverAbandonedRuns());
            Assert.Equal(healthyRun.Id, recovered.Run.Id);

            FlowRunRecord persisted = LoadRun(db, run.Id);
            Assert.Equal(FlowStatus.Runing, persisted.Status);
            Assert.Null(persisted.CompletedTimeUtc);
            Assert.Null(persisted.RecoveredTimeUtc);
            Assert.Equal(FlowStatus.Failed, LoadRun(db, healthyRun.Id).Status);
            Assert.Single(db.Queryable<FlowIncident>().ToList());
        });
    }

    private static FlowExecutionOwnerIdentity Owner(
        string instanceId,
        string machine,
        int processId,
        DateTime processStartedUtc)
    {
        return new FlowExecutionOwnerIdentity(
            instanceId,
            machine,
            processId,
            processStartedUtc);
    }

    private static FlowRunRecord BeginRun(
        SqlSugarClient db,
        FlowExecutionOwnerIdentity owner,
        IFlowProcessProbe probe,
        string runKey)
    {
        using var journal = new FlowExecutionJournal(db, owner, probe);
        return BeginRun(
            journal,
            runKey,
            templateId: 42,
            flowKey: $"flow-{runKey}");
    }

    private static FlowRunRecord BeginRun(
        FlowExecutionJournal journal,
        string runKey,
        int templateId,
        string? flowKey,
        byte[]? content = null)
    {
        content ??= [83, 84, 78, 68, 1, 9, 9, 9];
        FlowTemplateSnapshot snapshot = FlowTemplateSnapshotFactory.Create(
            templateId,
            content,
            flowKey: flowKey);
        return journal.BeginRun(snapshot, new FlowRunRecord
        {
            TemplateId = templateId,
            FlowKey = flowKey,
            FlowName = "Recovery test",
            SerialNumber = "SN-RECOVERY",
            BatchId = 20,
            RunKey = runKey,
            StartedTimeUtc = ProcessStartUtc.AddMinutes(1),
        });
    }

    private static FlowRunRecord LoadRun(SqlSugarClient db, int runId)
    {
        return db.Queryable<FlowRunRecord>().InSingle(runId);
    }

    private static void WithDatabase(Action<SqlSugarClient> test)
    {
        string dbPath = Path.Combine(
            Path.GetTempPath(),
            $"colorvision-flow-recovery-{Guid.NewGuid():N}.db");
        SqlSugarClient? db = null;
        try
        {
            db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={dbPath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute,
            });
            FlowDiagnosticsSchemaMigrator.EnsureSchema(db);
            test(db);
        }
        finally
        {
            if (db != null)
            {
                db.Ado.Close();
                db.Dispose();
            }
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
                File.Delete(dbPath);
        }
    }

    private sealed class StubProcessProbe : IFlowProcessProbe
    {
        private readonly Dictionary<int, FlowOwnerProcessState> states = [];

        public FlowOwnerProcessState DefaultState { get; init; } =
            FlowOwnerProcessState.Unknown;

        public int CallCount { get; private set; }

        public void Set(int processId, FlowOwnerProcessState state)
        {
            states[processId] = state;
        }

        public FlowOwnerProcessState GetState(
            int processId,
            DateTime expectedStartedUtc)
        {
            CallCount++;
            return states.TryGetValue(processId, out FlowOwnerProcessState state)
                ? state
                : DefaultState;
        }
    }
}
