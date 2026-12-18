using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.FlowProcessing.PostProcess;
using FlowEngineLib;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace ColorVision.UI.Tests;

public sealed class FlowExecutionJournalCoordinatorTests
{
    [Fact]
    public void ScopeRecordsHeartbeatAttemptIncidentAndFinalOutcome()
    {
        TimeSpan heartbeatInterval = TimeSpan.FromSeconds(5);
        var clock = new ManualHeartbeatTimeProvider();
        var journal = new RecordingJournal();
        using var coordinator = new FlowExecutionJournalCoordinator(
            () => journal,
            heartbeatInterval,
            clock);
        FlowTemplateSnapshot snapshot =
            FlowTemplateSnapshotFactory.Create(42, [83, 84, 78, 68, 1]);

        using FlowExecutionJournalScope scope =
            Assert.IsType<FlowExecutionJournalScope>(
                coordinator.TryBeginRun(snapshot, new FlowRunRecord
                {
                    TemplateId = 42,
                    FlowName = "Coordinator test",
                    SerialNumber = "SN-COORDINATOR",
                    RunKey = "coordinator-run",
                }));

        ManualHeartbeatTimer timer = Assert.IsType<ManualHeartbeatTimer>(clock.Timer);
        Assert.Equal(Timeout.InfiniteTimeSpan, timer.InitialDueTime);
        Assert.Equal(Timeout.InfiniteTimeSpan, timer.InitialPeriod);
        Assert.Equal(heartbeatInterval, timer.DueTime);
        Assert.Equal(heartbeatInterval, timer.Period);
        TimeSpan finalTick = TimeSpan.FromTicks(1);
        timer.AdvanceBy(heartbeatInterval - finalTick);
        Assert.Equal(0, journal.HeartbeatCount);
        timer.AdvanceBy(finalTick);
        Assert.Equal(1, journal.HeartbeatCount);

        Action? queuedHeartbeat = null;
        timer.AdvanceBy(heartbeatInterval, callback => queuedHeartbeat = callback);
        Action lateHeartbeat = Assert.IsType<Action>(queuedHeartbeat);
        Assert.Equal(1, journal.HeartbeatCount);

        FlowNodeAttempt attempt = Assert.IsType<FlowNodeAttempt>(
            scope.TryBeginAttempt(
                "node-a",
                "invocation-a",
                legacyNodeRecordId: 17));
        var complete = Assert.IsType<Action<FlowNodeAttempt?>>(
            scope.CaptureObservedNodeCompletion(
                "invocation-a", "node-a", "node-a", DateTime.UtcNow, "Failed", "NODE_FAILURE", "simulated"));
        complete(attempt);

        Assert.True(scope.TryCompleteRun(
            FlowStatus.Failed,
            321,
            FlowFinalOutcome.Failed));
        Assert.Equal(Timeout.InfiniteTimeSpan, timer.DueTime);
        Assert.Equal(Timeout.InfiniteTimeSpan, timer.Period);
        timer.AdvanceBy(heartbeatInterval);
        lateHeartbeat();
        Assert.Equal(1, journal.HeartbeatCount);
        Assert.Equal("invocation-a", journal.StartedAttempt?.InvocationId);
        Assert.Equal(17, journal.StartedAttempt?.LegacyNodeRecordId);
        Assert.Equal("Failed", journal.CompletedAttempt?.Outcome);
        Assert.Single(journal.Incidents);
        Assert.Contains(
            journal.Events,
            executionEvent => executionEvent.EventType == "RunStarted");
        Assert.Contains(
            journal.Events,
            executionEvent => executionEvent.EventType == "NodeStarted");
        Assert.Contains(
            journal.Events,
            executionEvent => executionEvent.EventType == "NodeCompleted");
        Assert.Equal(FlowFinalOutcome.Failed, journal.CompletedRun?.FinalOutcome);
    }

    [Fact]
    public void InitializationFailureReturnsQuicklyWithoutEscaping()
    {
        using var coordinator = new FlowExecutionJournalCoordinator(
            () => throw new InvalidOperationException("simulated init failure"));
        FlowTemplateSnapshot snapshot =
            FlowTemplateSnapshotFactory.Create(42, [83, 84, 78, 68, 1]);
        var stopwatch = Stopwatch.StartNew();

        FlowExecutionJournalScope? scope = coordinator.TryBeginRun(
            snapshot,
            new FlowRunRecord
            {
                TemplateId = 42,
                RunKey = "init-failure",
            });

        stopwatch.Stop();
        Assert.Null(scope);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void TransientCompletionFailureRetriesTheSameTerminalOutcome()
    {
        var journal = new RecordingJournal
        {
            CompleteRunFailuresBeforeSuccess = 1,
        };
        using var coordinator =
            new FlowExecutionJournalCoordinator(() => journal);
        using FlowExecutionJournalScope scope = BeginScope(
            coordinator,
            "transient-completion-failure");

        Assert.True(scope.TryCompleteRun(
            FlowStatus.Completed,
            654,
            FlowFinalOutcome.Succeeded));

        Assert.Equal(2, journal.CompleteRunCallCount);
        Assert.Equal(FlowStatus.Completed, journal.CompletedRun?.Status);
        Assert.Equal(654, journal.CompletedRun?.ElapsedMs);
        Assert.Equal(
            FlowFinalOutcome.Succeeded,
            journal.CompletedRun?.FinalOutcome);

        // A repeated identical terminal request is idempotent and does not
        // touch the journal again.
        Assert.True(scope.TryCompleteRun(
            FlowStatus.Completed,
            654,
            FlowFinalOutcome.Succeeded));
        scope.CompleteAtScopeExit(FlowStatus.Failed, 655, FlowFinalOutcome.Failed, "unused fallback");
        Assert.Equal(2, journal.CompleteRunCallCount);
        Assert.DoesNotContain(journal.Events, item => item.EventType == "RunEndedBeforeFinalization");
    }

    [Fact]
    public void FailedCompletionStaysRetryableAndRejectsDefaultFailedOutcome()
    {
        var journal = new RecordingJournal
        {
            CompleteRunFailuresBeforeSuccess = 2,
        };
        using var coordinator =
            new FlowExecutionJournalCoordinator(() => journal);
        using FlowExecutionJournalScope scope = BeginScope(
            coordinator,
            "retryable-completion-failure");
        DateTime completedTimeUtc = DateTime.UtcNow.AddMinutes(15);

        Assert.False(scope.TryCompleteRun(
            FlowStatus.Completed,
            777,
            FlowFinalOutcome.Succeeded,
            completedTimeUtc));
        Assert.Equal(2, journal.CompleteRunCallCount);

        // A caller cannot replace the remembered terminal tuple.
        Assert.False(scope.TryCompleteRun(
            FlowStatus.Failed,
            777,
            FlowFinalOutcome.Failed));
        Assert.Equal(2, journal.CompleteRunCallCount);

        Assert.True(scope.TryCompleteRun(
            FlowStatus.Completed,
            777,
            FlowFinalOutcome.Succeeded));
        Assert.Equal(3, journal.CompleteRunCallCount);
        Assert.Equal(FlowStatus.Completed, journal.CompletedRun?.Status);
        Assert.All(journal.CompletionRequests, request => Assert.Equal(completedTimeUtc, request.CompletedTimeUtc));
        Assert.Equal(completedTimeUtc, journal.CompletedRun?.CompletedTimeUtc);
        Assert.Equal(
            FlowFinalOutcome.Succeeded,
            journal.CompletedRun?.FinalOutcome);
    }

    [Fact]
    public void SynchronousLegacyWriteWaitIsBoundedWhenWriterNeverCompletes()
    {
        var completion = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var stopwatch = Stopwatch.StartNew();

        bool completed =
            FlowNodeRecordDataBaseHelper.TryGetSynchronousWriteResult(
                completion.Task,
                TimeSpan.FromMilliseconds(25),
                out int result);

        stopwatch.Stop();
        Assert.False(completed);
        Assert.Equal(0, result);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
    }

    private static FlowExecutionJournalScope BeginScope(
        FlowExecutionJournalCoordinator coordinator,
        string runKey)
    {
        FlowTemplateSnapshot snapshot =
            FlowTemplateSnapshotFactory.Create(42, [83, 84, 78, 68, 1]);
        return Assert.IsType<FlowExecutionJournalScope>(
            coordinator.TryBeginRun(snapshot, new FlowRunRecord
            {
                TemplateId = 42,
                FlowName = "Coordinator completion test",
                SerialNumber = "SN-COMPLETION",
                RunKey = runKey,
            }));
    }

    private sealed class ManualHeartbeatTimeProvider : TimeProvider
    {
        public ITimer? Timer { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer = new ManualHeartbeatTimer(callback, state, dueTime, period);
            return Timer;
        }
    }

    private sealed class ManualHeartbeatTimer(
        TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) : ITimer
    {
        private bool disposed;
        public TimeSpan InitialDueTime { get; } = dueTime;
        public TimeSpan InitialPeriod { get; } = period;
        public TimeSpan DueTime { get; private set; } = dueTime;
        public TimeSpan Period { get; private set; } = period;

        public bool Change(TimeSpan due, TimeSpan interval)
        {
            if (disposed)
                return false;
            DueTime = due;
            Period = interval;
            return true;
        }

        public void AdvanceBy(TimeSpan elapsed, Action<Action>? queue = null)
        {
            while (!disposed && DueTime != Timeout.InfiniteTimeSpan)
            {
                if (elapsed < DueTime)
                {
                    DueTime -= elapsed;
                    return;
                }

                elapsed -= DueTime;
                DueTime = Period > TimeSpan.Zero ? Period : Timeout.InfiniteTimeSpan;
                if (queue == null)
                    callback(state);
                else
                    queue(() => callback(state));
            }
        }

        public void Dispose() => disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class RecordingJournal : IFlowExecutionJournal
    {
        private long nextId = 100;

        public int HeartbeatCount;

        public ConcurrentBag<FlowExecutionEvent> Events { get; } = [];

        public ConcurrentBag<FlowIncident> Incidents { get; } = [];

        public FlowNodeAttempt? StartedAttempt { get; private set; }

        public FlowNodeAttempt? CompletedAttempt { get; private set; }

        public FlowRunRecord? CompletedRun { get; private set; }

        public int CompleteRunFailuresBeforeSuccess { get; init; }

        public int CompleteRunCallCount => CompletionRequests.Count;
        public List<(FlowStatus Status, long ElapsedMs, FlowFinalOutcome? FinalOutcome, DateTime? CompletedTimeUtc)> CompletionRequests { get; } = [];

        public FlowRunRecord BeginRun(
            FlowTemplateSnapshot snapshot,
            FlowRunRecord run)
        {
            run.Id = 11;
            run.Status = FlowStatus.Runing;
            run.StartedTimeUtc = DateTime.UtcNow;
            return run;
        }

        public FlowRunRecord HeartbeatRun(
            int runRecordId,
            DateTime? heartbeatTimeUtc = null)
        {
            Interlocked.Increment(ref HeartbeatCount);
            return new FlowRunRecord
            {
                Id = runRecordId,
                Status = FlowStatus.Runing,
                LastHeartbeatUtc = heartbeatTimeUtc ?? DateTime.UtcNow,
            };
        }

        public IReadOnlyList<FlowRunRecoveryResult> RecoverAbandonedRuns(
            DateTime? recoveredTimeUtc = null)
        {
            return [];
        }

        public FlowExecutionEvent AppendEvent(
            FlowExecutionEvent executionEvent)
        {
            executionEvent.Id = Interlocked.Increment(ref nextId);
            Events.Add(executionEvent);
            return executionEvent;
        }

        public FlowNodeAttempt BeginAttempt(FlowNodeAttempt attempt)
        {
            attempt.Id = Interlocked.Increment(ref nextId);
            attempt.AttemptNo = 1;
            StartedAttempt = attempt;
            return attempt;
        }

        public FlowNodeAttempt CompleteAttempt(
            long attemptId,
            string outcome,
            string? errorCode = null,
            string? errorMessage = null,
            DateTime? completedTimeUtc = null)
        {
            FlowNodeAttempt attempt = StartedAttempt
                ?? throw new InvalidOperationException();
            attempt.CompletedTimeUtc = completedTimeUtc ?? DateTime.UtcNow;
            attempt.Outcome = outcome;
            attempt.ErrorCode = errorCode;
            attempt.ErrorMessage = errorMessage;
            CompletedAttempt = attempt;
            return attempt;
        }

        public FlowIncident CreateIncident(FlowIncident incident)
        {
            incident.Id = Interlocked.Increment(ref nextId);
            Incidents.Add(incident);
            return incident;
        }

        public FlowRunRecord CompleteRun(
            int runRecordId,
            FlowStatus status,
            long elapsedMs,
            DateTime? completedTimeUtc = null,
            FlowFinalOutcome? finalOutcome = null)
        {
            CompletionRequests.Add((status, elapsedMs, finalOutcome, completedTimeUtc));
            if (CompleteRunCallCount <= CompleteRunFailuresBeforeSuccess)
                throw new InvalidOperationException("simulated completion failure");

            CompletedRun = new FlowRunRecord
            {
                Id = runRecordId,
                Status = status,
                FinalOutcome = finalOutcome,
                ElapsedMs = elapsedMs,
                CompletedTimeUtc = completedTimeUtc,
            };
            return CompletedRun;
        }

        public void Dispose()
        {
        }
    }
}
