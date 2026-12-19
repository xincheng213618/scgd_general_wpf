using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotTurnPlanUpdateTests
{
    [Fact]
    public void StateStoreSavesAndReopensAssistantTaskLedger()
    {
        var root = Path.Combine(Path.GetTempPath(), nameof(CopilotTurnPlanUpdateTests), Guid.NewGuid().ToString("N"));
        var store = new CopilotChatStateStore(root);
        var source = CreateAssistantWithTaskLedger();
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Messages.Add(source);
        var state = new CopilotChatState
        {
            ActiveProfileId = "profile",
            ActiveConversationId = conversation.Id,
            Conversations = [conversation],
        };

        try
        {
            store.Save(state);
            var reopenedStore = new CopilotChatStateStore(root);
            var restored = reopenedStore.Load();

            Assert.Equal(CopilotChatStateLoadSource.Primary, reopenedStore.LastLoadStatus.Source);
            AssertRestoredTaskLedger(source, Assert.Single(Assert.Single(restored.Conversations).Messages));
        }
        finally
        {
            // Remove only the test's named state file; leave any diagnostic or recovery artifacts intact.
            File.Delete(store.StateFilePath);
        }
    }

    private static CopilotChatMessage CreateAssistantWithTaskLedger() => new(CopilotChatRole.Assistant, "Inspection complete; verification pending.")
    {
        RequestMode = CopilotAgentMode.Auto,
        AgentTaskLedger = new CopilotAgentTaskLedgerSnapshot
        {
            Mode = "plan",
            ResumedFromCheckpoint = true,
            Items =
            [
                new() { Id = 3, Title = "Inspect", Description = "Read the current state.", IsComplete = true },
                new() { Id = 8, Title = "Verify", Description = "Check the result." },
            ],
        },
    };

    private static void AssertRestoredTaskLedger(CopilotChatMessage source, CopilotChatMessage restored)
    {
        var ledger = restored.AgentTaskLedger;
        Assert.NotSame(source.AgentTaskLedger, ledger);
        Assert.Equal("plan", ledger.Mode);
        Assert.True(ledger.ResumedFromCheckpoint);
        Assert.Equal(2, ledger.TotalCount);
        Assert.Equal(1, ledger.CompletedCount);
        Assert.Equal(1, ledger.RemainingCount);
        for (var index = 0; index < ledger.Items.Count; index++)
        {
            Assert.NotSame(source.AgentTaskLedger.Items[index], ledger.Items[index]);
            Assert.Equal(source.AgentTaskLedger.Items[index].Id, ledger.Items[index].Id);
            Assert.Equal(source.AgentTaskLedger.Items[index].Title, ledger.Items[index].Title);
            Assert.Equal(source.AgentTaskLedger.Items[index].Description, ledger.Items[index].Description);
            Assert.Equal(source.AgentTaskLedger.Items[index].IsComplete, ledger.Items[index].IsComplete);
        }
        Assert.Throws<InvalidOperationException>(() => ledger.Mode = "execute");
        Assert.Throws<InvalidOperationException>(() => ledger.Items[1].IsComplete = true);
    }

    [Fact]
    public void TaskLedgerNormalizationBoundsUntrustedPersistedPlans()
    {
        var ledger = new CopilotAgentTaskLedgerSnapshot
        {
            Mode = "unexpected",
            Items = Enumerable.Range(0, CopilotAgentTaskLedgerSnapshot.MaxItems + 5)
                .Select(index => new CopilotAgentTaskItem
                {
                    Id = index,
                    Title = "  " + new string('t', CopilotAgentTaskItem.MaxTitleLength + 20) + "  ",
                    Description = "  " + new string('d', CopilotAgentTaskItem.MaxDescriptionLength + 20) + "  ",
                })
                .ToArray(),
        };

        Assert.True(ledger.EnsureValid());

        Assert.Equal("execute", ledger.Mode);
        Assert.Equal(CopilotAgentTaskLedgerSnapshot.MaxItems, ledger.Items.Count);
        Assert.All(ledger.Items, item => Assert.Equal(CopilotAgentTaskItem.MaxTitleLength, item.Title.Length));
        Assert.All(ledger.Items, item => Assert.Equal(CopilotAgentTaskItem.MaxDescriptionLength, item.Description.Length));
    }

    [Fact]
    public void ReducerRequiresFinalPlanSnapshotBeforeAgentTurnCompletion()
    {
        var result = CreateAgentResult(new CopilotAgentTaskLedgerSnapshot
        {
            Mode = "execute",
            Items = [new CopilotAgentTaskItem { Id = 1, Title = "Verify", IsComplete = true }],
        });
        var state = CopilotTurnEventReducer.Reduce(
            CreateStartedState(CopilotAgentMode.Auto),
            new CopilotTurnAgentEvent(CopilotAgentEvent.Completed()));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CopilotTurnEventReducer.Reduce(state, new CopilotTurnCompletedEvent(result)));

        Assert.Contains("before its final plan update", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReducerRejectsDuplicatePlanSnapshots()
    {
        var snapshot = CopilotTurnPlanSnapshot.FromTaskLedger(new CopilotAgentTaskLedgerSnapshot
        {
            Mode = "plan",
            Items = [new CopilotAgentTaskItem { Id = 1, Title = "Design" }],
        });
        var state = CopilotTurnEventReducer.Reduce(
            CreateStartedState(CopilotAgentMode.Plan),
            new CopilotTurnPlanUpdatedEvent(snapshot));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CopilotTurnEventReducer.Reduce(
                state,
                new CopilotTurnPlanUpdatedEvent(CopilotTurnPlanSnapshot.FromTaskLedger(snapshot.ToTaskLedgerSnapshot()))));

        Assert.Contains("duplicate plan snapshot", exception.Message, StringComparison.Ordinal);
    }

    private static CopilotTurnResult CreateAgentResult(CopilotAgentTaskLedgerSnapshot ledger) =>
        CopilotTurnResult.FromAgent(
            CopilotAgentMode.Auto,
            CopilotTokenUsage.Empty,
            new CopilotAgentRunResult { TaskLedger = ledger });

    private static CopilotTurnEventState CreateStartedState(CopilotAgentMode mode) =>
        CopilotTurnEventReducer.Reduce(
            CopilotTurnEventState.Create(mode),
            new CopilotTurnStartedEvent(mode));
}
