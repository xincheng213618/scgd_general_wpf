using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing
{
    internal sealed class FlowRuntimeActivitySnapshot
    {
        public bool HasObservedRun { get; init; }

        public bool EngineRunning { get; init; }

        public DateTimeOffset? EngineStartedAt { get; init; }

        public string LastRunStatus { get; init; } = string.Empty;

        public long? LastRunDurationMilliseconds { get; init; }
    }

    internal static class FlowRuntimeActivityRegistry
    {
        private static readonly object SyncRoot = new();
        private static readonly Dictionary<FlowControl, DateTimeOffset> Active =
            new(ReferenceEqualityComparer.Instance);
        private static bool _hasObservedRun;
        private static Guid _lastExecutionId;
        private static string _lastRunStatus = string.Empty;
        private static long? _lastRunDurationMilliseconds;

        internal static void MarkStarted(FlowControl owner)
        {
            ArgumentNullException.ThrowIfNull(owner);
            lock (SyncRoot)
            {
                Active[owner] = DateTimeOffset.UtcNow;
                _hasObservedRun = true;
            }
        }

        internal static void MarkCompleted(FlowControl owner, Guid executionId, FlowStatus status, long durationMilliseconds)
        {
            ArgumentNullException.ThrowIfNull(owner);
            lock (SyncRoot)
            {
                Active.Remove(owner);
                _hasObservedRun = true;
                _lastExecutionId = executionId;
                _lastRunStatus = status.ToString();
                _lastRunDurationMilliseconds = durationMilliseconds > 0 ? durationMilliseconds : null;
            }
        }

        internal static void UpdateFinalOutcome(Guid executionId, FlowStatus status, long durationMilliseconds)
        {
            if (executionId == Guid.Empty)
                return;
            lock (SyncRoot)
            {
                if (executionId != _lastExecutionId)
                    return;
                _lastRunStatus = status.ToString();
                _lastRunDurationMilliseconds = durationMilliseconds > 0 ? durationMilliseconds : null;
            }
        }

        internal static FlowRuntimeActivitySnapshot Capture()
        {
            lock (SyncRoot)
            {
                DateTimeOffset? startedAt = Active.Count == 0
                    ? null
                    : Active.Values.Min();
                return new FlowRuntimeActivitySnapshot
                {
                    HasObservedRun = _hasObservedRun,
                    EngineRunning = Active.Count > 0,
                    EngineStartedAt = startedAt,
                    LastRunStatus = _lastRunStatus,
                    LastRunDurationMilliseconds = _lastRunDurationMilliseconds,
                };
            }
        }
    }
}
