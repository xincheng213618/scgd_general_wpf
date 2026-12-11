using Newtonsoft.Json.Linq;
using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotQueuedFollowUpRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartDispatchRejectsAnUnavailableCapturedSolutionEvenWhenTheActiveDocumentStillExists(bool replacedByFile)
    {
        var root = Path.Combine(Path.GetTempPath(), $"copilot-recovery-root-{Guid.NewGuid():N}");
        var solutionDirectory = Path.Combine(root, "solution");
        var activeDocument = Path.Combine(root, "reference.txt");
        Directory.CreateDirectory(solutionDirectory);
        File.WriteAllText(activeDocument, "captured document");
        try
        {
            var captured = CopilotQueuedFollowUpHostContext.Capture(
                new CopilotAgentHostContextSnapshot(activeDocument, solutionDirectory, []));
            var restored = Assert.IsType<CopilotQueuedFollowUpHostContext>(
                JObject.FromObject(captured).ToObject<CopilotQueuedFollowUpHostContext>());
            Assert.True(restored.TryCreateHostContext([], string.Empty, out _));

            Directory.Delete(solutionDirectory);
            if (replacedByFile)
                File.WriteAllText(solutionDirectory, "replaced workspace");

            Assert.False(restored.TryCreateHostContext([], string.Empty, out var unavailableContext));
            Assert.Null(unavailableContext);

            restored.SolutionDirectoryPath = string.Empty;
            Assert.True(restored.TryCreateHostContext([], string.Empty, out var documentOnlyContext));
            Assert.Equal(activeDocument, documentOnlyContext?.ActiveDocumentPath);
        }
        finally
        {
            File.Delete(activeDocument);
            if (File.Exists(solutionDirectory))
                File.Delete(solutionDirectory);
            if (Directory.Exists(solutionDirectory))
                Directory.Delete(solutionDirectory);
            Directory.Delete(root);
        }
    }

    [Fact]
    public void PersistedComposerStatesOwnDeepSnapshots()
    {
        var source = CopilotComposerStash.Capture(
            "review the branch",
            6,
            CopilotAgentMode.Review,
            [CopilotAttachmentItem.CreateContext("captured context")],
            new CopilotWorkspaceReviewTargetContext
            {
                Target = CopilotWorkspaceReviewTarget.BaseBranch,
                Revision = "origin/develop",
            });
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.ComposerStash = source;
        var recovery = new CopilotQueuedFollowUpRecoveryRecord
        {
            ComposerState = source,
        };

        source.Text = "changed source";
        source.Attachments[0].Value = "changed attachment";
        source.WorkspaceReviewTarget!.Revision = "changed-revision";

        Assert.NotSame(source, conversation.ComposerStash);
        Assert.NotSame(source, recovery.ComposerState);
        Assert.NotSame(conversation.ComposerStash, recovery.ComposerState);
        Assert.Equal("review the branch", conversation.ComposerStash?.Text);
        Assert.Equal("captured context", conversation.ComposerStash?.Attachments[0].Value);
        Assert.Equal("origin/develop", conversation.ComposerStash?.WorkspaceReviewTarget?.Revision);
        Assert.Equal("review the branch", recovery.ComposerState?.Text);
        Assert.Equal("captured context", recovery.ComposerState?.Attachments[0].Value);
        Assert.Equal("origin/develop", recovery.ComposerState?.WorkspaceReviewTarget?.Revision);
    }

    [Fact]
    public void StartupKeepsDurableQueueItemsAndMigratesLegacyRecordsToDrafts()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        var durable = CreateRecovery("queued-run-1", conversation.Id, "resume in order");
        durable.ProfileId = "profile";
        durable.QueuedAtUtc = new DateTimeOffset(2026, 8, 10, 8, 30, 0, TimeSpan.Zero);
        durable.ResumeAfterRestart = true;
        var state = new CopilotChatState
        {
            Conversations = [conversation],
            QueuedFollowUpRecoveries =
            [
                durable,
                CreateRecovery("queued-run-2", conversation.Id, "legacy draft"),
            ],
        };

        Assert.True(CopilotQueuedFollowUpRecovery.PrepareForRestartDispatch(state));

        var retained = Assert.Single(state.QueuedFollowUpRecoveries);
        Assert.Same(durable, retained);
        Assert.Equal("legacy draft", conversation.DraftText);
        Assert.Equal(1, state.RecoveredQueuedFollowUpCount);
        Assert.Equal(0, state.ResumedQueuedFollowUpCount);
    }

    [Fact]
    public void OversizedRecoveryRecordCannotBecomeAValidQueuedPrefix()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        var prompt = new string('x', CopilotQueuedFollowUpRecoveryRecord.MaximumPromptCharacters + 1);
        var recovery = CreateRecovery("oversized-run", conversation.Id, prompt);
        recovery.ProfileId = "profile";
        recovery.ResumeAfterRestart = true;
        var state = new CopilotChatState
        {
            Conversations = [conversation],
            QueuedFollowUpRecoveries = [recovery],
        };

        Assert.False(recovery.TryGetNormalized(out _, out _, out _));
        Assert.Equal(prompt, recovery.ComposerState!.Text);
        Assert.True(CopilotQueuedFollowUpRecovery.PrepareForRestartDispatch(state));
        Assert.Empty(state.QueuedFollowUpRecoveries);
        Assert.Empty(conversation.DraftText);
        Assert.Equal(0, state.RecoveredQueuedFollowUpCount);
        Assert.Equal(0, state.ResumedQueuedFollowUpCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartupRestoresAnUnresumableQueueItemAndItsConversationSuccessorsToDrafts(bool invalidHostContext)
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.DraftText = "newer draft";
        var otherConversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        const string firstPrompt = "resume in the captured workspace";
        var laterPrompt = invalidHostContext ? firstPrompt : "verify after the first request";
        var durable = CreateRecovery("queued-run-1", conversation.Id, firstPrompt,
            invalidHostContext ? CopilotAgentMode.Code : CopilotAgentMode.Auto);
        durable.ProfileId = "profile";
        durable.ResumeAfterRestart = invalidHostContext;
        if (invalidHostContext)
        {
            durable.HostContext = new CopilotQueuedFollowUpHostContext
            {
                SolutionDirectoryPath = "relative-workspace",
            };
        }
        var successor = CreateRecovery("queued-run-2", conversation.Id, laterPrompt,
            invalidHostContext ? CopilotAgentMode.Review : CopilotAgentMode.Auto);
        successor.ProfileId = "profile";
        successor.ResumeAfterRestart = true;
        var independent = CreateRecovery("queued-run-3", otherConversation.Id, "independent conversation");
        independent.ProfileId = "profile";
        independent.ResumeAfterRestart = true;
        var state = new CopilotChatState
        {
            Conversations = [conversation, otherConversation],
            QueuedFollowUpRecoveries = [durable, independent, successor],
        };

        Assert.True(CopilotQueuedFollowUpRecovery.PrepareForRestartDispatch(state));

        Assert.Same(independent, Assert.Single(state.QueuedFollowUpRecoveries));
        Assert.Equal("newer draft" + Environment.NewLine + Environment.NewLine
            + CopilotQueuedFollowUpRecovery.FormatRestoredDraft(
                invalidHostContext ? [$"[Code] {firstPrompt}", $"[Review] {laterPrompt}"] : [firstPrompt, laterPrompt]), conversation.DraftText);
        Assert.Empty(otherConversation.DraftText);
        Assert.Equal(2, state.RecoveredQueuedFollowUpCount);
    }

    [Fact]
    public void StartupDropsAutomaticGoalContinuationInsteadOfRestoringItAsUserDraft()
    {
        var createdAt = new DateTimeOffset(2026, 8, 11, 9, 0, 0, TimeSpan.Zero);
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Goal = CopilotConversationGoal.Create("持续迭代 Copilot", createdAt);
        var automaticDocument = JObject.FromObject(CreateRecovery(
            "goal-run-1",
            conversation.Id,
            "internal automatic continuation"));
        automaticDocument[nameof(CopilotQueuedFollowUp.GoalId)] = conversation.Goal.Id;
        var automatic = automaticDocument.ToObject<CopilotQueuedFollowUpRecoveryRecord>();
        Assert.NotNull(automatic);
        var state = new CopilotChatState
        {
            Conversations = [conversation],
            QueuedFollowUpRecoveries = [automatic],
        };

        Assert.True(CopilotQueuedFollowUpRecovery.PrepareForRestartDispatch(state));

        Assert.Empty(state.QueuedFollowUpRecoveries);
        Assert.Empty(conversation.DraftText);
        Assert.Equal(0, state.RecoveredQueuedFollowUpCount);
        Assert.Equal(0, state.ResumedQueuedFollowUpCount);
    }

    [Fact]
    public void StartupRetainsExplicitGoalStartForTheMatchingActiveGoal()
    {
        var createdAt = new DateTimeOffset(2026, 8, 11, 9, 30, 0, TimeSpan.Zero);
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Goal = CopilotConversationGoal.Create("持续迭代 Copilot", createdAt);
        var explicitStart = CreateRecovery(
            "goal-start-1",
            conversation.Id,
            conversation.Goal.Objective);
        explicitStart.GoalId = conversation.Goal.Id;
        explicitStart.AutomaticGoalContinuation = false;
        explicitStart.ProfileId = "profile";
        explicitStart.ResumeAfterRestart = true;
        var state = new CopilotChatState
        {
            Conversations = [conversation],
            QueuedFollowUpRecoveries = [explicitStart],
        };

        Assert.False(CopilotQueuedFollowUpRecovery.PrepareForRestartDispatch(state));

        Assert.Same(explicitStart, Assert.Single(state.QueuedFollowUpRecoveries));
        Assert.Empty(conversation.DraftText);
        Assert.Equal(0, state.RecoveredQueuedFollowUpCount);
    }

    [Fact]
    public void StartupDropsDurableRecordAfterItsUserMessageWasPersisted()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, "already persisted")
        {
            Id = "queued-run-1",
        });
        var durable = CreateRecovery("queued-run-1", conversation.Id, "do not replay");
        durable.ProfileId = "profile";
        durable.ResumeAfterRestart = true;
        var state = new CopilotChatState
        {
            Conversations = [conversation],
            QueuedFollowUpRecoveries = [durable],
        };

        Assert.True(CopilotQueuedFollowUpRecovery.PrepareForRestartDispatch(state));

        Assert.Empty(state.QueuedFollowUpRecoveries);
        Assert.Empty(conversation.DraftText);
        Assert.Equal(0, state.RecoveredQueuedFollowUpCount);
    }

    [Fact]
    public void StartupAutoDispatchRequiresAnIdleCompletedConversation()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        var completed = new CopilotChatMessage(CopilotChatRole.Assistant, "done")
        {
            AgentStopReason = CopilotAgentStopReason.Completed,
        };
        conversation.Messages.Add(completed);

        Assert.True(CopilotQueuedFollowUpRecovery.CanAutoDispatch(conversation));

        completed.AgentStopReason = CopilotAgentStopReason.ProviderFailure;
        Assert.False(CopilotQueuedFollowUpRecovery.CanAutoDispatch(conversation));

        completed.AgentStopReason = CopilotAgentStopReason.Completed;
        completed.MarkResponseInterrupted("application exited");
        Assert.False(CopilotQueuedFollowUpRecovery.CanAutoDispatch(conversation));
    }

    [Fact]
    public void PersistedQueuedUserMessageIsNotRestoredToTheDraft()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, "already persisted")
        {
            Id = "queued-run-1",
        });
        var state = new CopilotChatState
        {
            Conversations = [conversation],
            QueuedFollowUpRecoveries =
            [
                CreateRecovery("queued-run-1", conversation.Id, "do not duplicate"),
            ],
        };

        Assert.True(CopilotQueuedFollowUpRecovery.PrepareForRestartDispatch(state));

        Assert.Empty(conversation.DraftText);
        Assert.Equal(0, state.RecoveredQueuedFollowUpCount);
        Assert.Empty(state.QueuedFollowUpRecoveries);
    }

    [Fact]
    public void AutomaticGoalContinuationIsNeverRestoredToTheUserDraft()
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        var automatic = CreateRecovery(
            "goal-run-1",
            conversation.Id,
            "internal automatic continuation");
        automatic.GoalId = "goal-1";
        var state = new CopilotChatState
        {
            Conversations = [conversation],
            QueuedFollowUpRecoveries = [automatic],
        };

        Assert.True(CopilotQueuedFollowUpRecovery.RestoreRecordToDraft(state, automatic.RunId));

        Assert.Empty(conversation.DraftText);
        Assert.Empty(state.QueuedFollowUpRecoveries);
        Assert.Equal(0, state.RecoveredQueuedFollowUpCount);
    }

    [Theory]
    [InlineData(CopilotAgentMode.Auto, false)]
    [InlineData(CopilotAgentMode.Auto, true)]
    [InlineData(CopilotAgentMode.Plan, true)]
    public void RestoreRecordToDraftPreservesOtherQueuedRecoveries(
        CopilotAgentMode existingMode, bool hasNewerDraft)
    {
        var conversation = CopilotConversationRecord.CreateEmpty("profile", "Profile");
        const string newerDraft = "Keep this newer request in its selected mode.";
        conversation.DraftText = hasNewerDraft ? newerDraft : string.Empty;
        conversation.DraftRequestMode = existingMode;
        var reviewTarget = new CopilotWorkspaceReviewTargetContext
        {
            Target = CopilotWorkspaceReviewTarget.WorkingTree,
        };
        var state = new CopilotChatState
        {
            Conversations = [conversation],
            QueuedFollowUpRecoveries =
            [
                CreateRecovery(
                    "queued-run-1",
                    conversation.Id,
                    "restore this review",
                    CopilotAgentMode.Review,
                    reviewTarget),
                CreateRecovery("queued-run-2", conversation.Id, "leave this queued"),
            ],
        };

        Assert.True(CopilotQueuedFollowUpRecovery.RestoreRecordToDraft(state, "queued-run-1"));

        Assert.Equal(hasNewerDraft
            ? newerDraft + Environment.NewLine + Environment.NewLine + "[Review] restore this review"
            : "restore this review", conversation.DraftText);
        Assert.Equal(hasNewerDraft ? existingMode : CopilotAgentMode.Review, conversation.DraftRequestMode);
        if (hasNewerDraft)
            Assert.Null(conversation.DraftWorkspaceReviewTarget);
        else
            Assert.Equal(CopilotWorkspaceReviewTarget.WorkingTree, conversation.DraftWorkspaceReviewTarget?.Target);
        var remaining = Assert.Single(state.QueuedFollowUpRecoveries);
        Assert.Equal("queued-run-2", remaining.RunId);
        Assert.Equal(0, state.RecoveredQueuedFollowUpCount);
    }

    private static CopilotQueuedFollowUpRecoveryRecord CreateRecovery(
        string runId,
        string conversationId,
        string prompt,
        CopilotAgentMode mode = CopilotAgentMode.Auto,
        CopilotWorkspaceReviewTargetContext? reviewTarget = null) => new()
        {
            RunId = runId,
            ConversationId = conversationId,
            ComposerState = CopilotComposerStash.Capture(
                prompt,
                prompt.Length,
                mode,
                Array.Empty<CopilotAttachmentItem>(),
                reviewTarget),
        };
}
