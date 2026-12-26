using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotAgentSessionCheckpointTests
{
    [Fact]
    public void StateStoreRoundTripPreservesCheckpointEventOffsetAndIdentity()
    {
        var instant = new DateTimeOffset(2026, 8, 19, 9, 30, 0, TimeSpan.Zero);
        var offset = TimeZoneInfo.Local.GetUtcOffset(instant) == TimeSpan.FromMinutes(345)
            ? TimeSpan.FromMinutes(-210)
            : TimeSpan.FromMinutes(345);
        var occurredAt = instant.ToOffset(offset).AddTicks(1234);
        var sourceEvent = CreateEvent(1, CopilotAgentTaskEventIds.CreateRunId(), occurredAt);
        var checkpoint = CreateCheckpoint(new CopilotAgentTaskEventJournalSnapshot
        {
            Events = [sourceEvent],
        }, updatedAtUtc: occurredAt);
        Assert.True(checkpoint.IsStructurallyValid());
        var conversation = CopilotConversationRecord.CreateEmpty("test-profile", "Profile");
        Assert.True(conversation.SetAgentSessionCheckpoint(checkpoint));
        var state = new CopilotChatState
        {
            ActiveProfileId = conversation.ProfileId,
            ActiveConversationId = conversation.Id,
            Conversations = [conversation],
        };
        var root = Directory.CreateTempSubdirectory("CopilotCheckpointOffset-").FullName;
        try
        {
            new CopilotChatStateStore(root).Save(state);
            var reopenedStore = new CopilotChatStateStore(root);
            var restoredState = reopenedStore.Load();

            Assert.Equal(CopilotChatStateLoadSource.Primary, reopenedStore.LastLoadStatus.Source);
            var restored = Assert.IsType<CopilotAgentSessionCheckpoint>(
                Assert.Single(restoredState.Conversations).AgentSessionCheckpoint);
            Assert.True(restored.IsStructurallyValid());
            var restoredEvent = Assert.Single(restored.TaskEventJournal.Events);
            Assert.Equal(sourceEvent.Id, restoredEvent.Id);
            Assert.True(occurredAt.EqualsExact(restoredEvent.OccurredAtUtc));
            Assert.True(occurredAt.EqualsExact(restored.UpdatedAtUtc));
        }
        finally
        {
            var resolved = Path.GetFullPath(root);
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), resolved, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("CopilotCheckpointOffset-", Path.GetFileName(resolved), StringComparison.Ordinal);
            Directory.Delete(resolved, recursive: true);
        }
    }

    [Fact]
    public void CancelledConversationDoesNotResurrectLaggingCheckpoint()
    {
        var journal = new CopilotAgentTaskEventJournalBuilder();
        journal.RecordRunStarted([]);
        var laggingCheckpoint = CreateCheckpoint(journal.Snapshot());
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.SetAgentSessionCheckpoint(laggingCheckpoint);
        conversation.CompleteOpenAgentRun(
            CopilotAgentStopReason.Cancelled,
            CopilotAgentControlIntent.Cancel);

        Assert.False(conversation.SetAgentSessionCheckpoint(laggingCheckpoint));

        Assert.Null(conversation.AgentSessionCheckpoint);
    }

    private static CopilotAgentSessionCheckpoint CreateCheckpoint(
        CopilotAgentTaskEventJournalSnapshot taskEventJournal,
        DateTimeOffset? updatedAtUtc = null)
    {
        var candidate = new CopilotAgentSessionCheckpoint
        {
            ProfileKey = "test-profile",
            SerializedSessionJson = "{}",
            TaskEventJournal = taskEventJournal,
            ConversationMemory = [],
            UpdatedAtUtc = updatedAtUtc ?? default,
        };
        return CopilotAgentSessionCheckpoint.TryCreateSnapshot(candidate, out var snapshot)
            ? snapshot
            : candidate;
    }

    private static CopilotAgentTaskEvent CreateEvent(
        long sequence,
        string runId,
        DateTimeOffset occurredAtUtc)
    {
        return new CopilotAgentTaskEvent
        {
            Sequence = sequence,
            Id = CopilotAgentTaskEventIds.CreateEventId(
                sequence,
                runId,
                CopilotAgentTaskEventType.TaskLedgerCaptured,
                occurredAtUtc),
            Type = CopilotAgentTaskEventType.TaskLedgerCaptured,
            OccurredAtUtc = occurredAtUtc,
            RunId = runId,
            SubjectId = runId,
            State = "test",
        };
    }
}
