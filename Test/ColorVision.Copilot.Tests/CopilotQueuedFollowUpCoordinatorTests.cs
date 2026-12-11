using Newtonsoft.Json.Linq;
using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotQueuedFollowUpCoordinatorTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task NewFollowUpCreatesOneDurableRecoveryRecord()
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);
        CopilotQueuedFollowUp? queuedItem = null;

        try
        {
            var request = CreateRequest("conversation-1", "continue once");

            Assert.True(queue.TrySchedule(
                request,
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out queuedItem,
                out var admission));
            Assert.True(admission.IsAllowed);

            Assert.Same(queuedItem, Assert.Single(queue.Items));
            var recovery = Assert.Single(state.QueuedFollowUpRecoveries);
            Assert.Equal(queuedItem!.RunId, recovery.RunId);
            Assert.Equal(request.ConversationId, recovery.ConversationId);
            Assert.Equal(request.Prompt, Assert.IsType<CopilotComposerStash>(recovery.ComposerState).Text);
            Assert.Equal(request.Profile.Id, recovery.ProfileId);
            Assert.True(recovery.ResumeAfterRestart);
            Assert.NotNull(recovery.HostContext);

            Assert.False(queue.PreserveForRestart());
            Assert.Single(state.QueuedFollowUpRecoveries);
        }
        finally
        {
            if (queuedItem != null)
                busyHost.Host.RequestCancel(queuedItem.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforeRegistrationCompletesCannotResurrectTheQueuedRequest(bool cancelFromCollectionNotification)
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);
        var acceptedCancellations = 0;
        if (cancelFromCollectionNotification)
        {
            queue.Items.CollectionChanged += (_, args) =>
            {
                if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add
                    && args.NewItems?[0] is CopilotQueuedFollowUp item
                    && busyHost.Host.RequestCancelQueued(item.RunId))
                {
                    acceptedCancellations++;
                }
            };
            queue.Items.CollectionChanged += static (_, _) => { };
        }
        else
        {
            busyHost.Host.Changed += (_, args) =>
            {
                if (args.Kind == CopilotAgentTaskHostChangeKind.Queued
                    && busyHost.Host.RequestCancelQueued(args.Run.Id))
                {
                    acceptedCancellations++;
                }
            };
        }
        CopilotQueuedFollowUp? queuedItem = null;

        try
        {
            var scheduled = queue.TrySchedule(
                CreateRequest("conversation-1", "cancelled follow-up"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out queuedItem,
                out var admission);

            Assert.Equal(1, acceptedCancellations);
            Assert.False(scheduled);
            Assert.Equal(CopilotRequestAdmissionReason.RequestCancelled, admission.Reason);
            Assert.Null(queuedItem);
            Assert.Empty(queue.Items);
            Assert.Empty(state.QueuedFollowUpRecoveries);
            Assert.Empty(busyHost.Host.QueuedRuns);
        }
        finally
        {
            if (queuedItem != null)
                busyHost.Host.RequestCancelQueued(queuedItem.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoringACancelledRequestRemovesItsProjectionAndOnlyShutdownPreservesRecovery(bool shutdown)
    {
        var host = new CopilotAgentTaskHost();
        var item = CreateRequest("conversation-1", "restored follow-up").Create("persisted-run");
        var recovery = CreateRecovery(item.RunId, item.ConversationId);
        recovery.ResumeAfterRestart = true;
        var state = new CopilotChatState { QueuedFollowUpRecoveries = [recovery] };
        var queue = new CopilotQueuedFollowUpCoordinator(state, host);
        ForwardHostChanges(host, queue);
        host.Changed += (_, args) =>
        {
            if (args.Kind != CopilotAgentTaskHostChangeKind.Queued)
                return;
            if (shutdown)
            {
                queue.BeginShutdown();
                host.Shutdown();
            }
            else
            {
                host.RequestCancelQueued(args.Run.Id);
            }
        };

        Assert.False(queue.TryRestore(item, static (_, _) => Task.CompletedTask, allowAutomaticDispatch: true));

        Assert.Empty(queue.Items);
        Assert.False(queue.TryGet(item.RunId, out _));
        Assert.Empty(host.QueuedRuns);
        if (shutdown)
            Assert.Same(recovery, Assert.Single(state.QueuedFollowUpRecoveries));
        else
            Assert.Empty(state.QueuedFollowUpRecoveries);
    }

    [Fact]
    public async Task DurableRecoveryOwnsTheQueuedWorkspaceAndLiveContextSnapshot()
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);
        CopilotQueuedFollowUp? queuedItem = null;
        string capturedDirectory = Path.Combine(Path.GetTempPath(), $"colorvision-queued-context-{Guid.NewGuid():N}");
        string activeDocumentPath = Path.Combine(capturedDirectory, "inspection.json");
        string referenceDirectory = Path.Combine(capturedDirectory, "reference");
        Directory.CreateDirectory(referenceDirectory);
        File.WriteAllText(activeDocumentPath, "{}");
        var hostContext = new CopilotAgentHostContextSnapshot(
            activeDocumentPath,
            capturedDirectory,
            [],
            new CopilotLiveContext
            {
                SourceId = "device-service:42",
                Title = "Captured device",
                SnapshotItems = [new CopilotContextItem { Title = "State", Content = "Status: offline\nUpdated: now" }],
            },
            additionalReadRootPaths: [referenceDirectory]);

        try
        {
            var request = new CopilotQueuedFollowUpRequest(
                "conversation-1",
                "Conversation",
                "continue diagnosing this device",
                CopilotAgentMode.Auto,
                CopilotProfileConfig.CreateDefault(),
                hostContext,
                AgentSkillReference: null,
                new CopilotTurnRuntimeConfigSnapshot(new CopilotAgentDefaultsConfig(), []),
                WorkspaceReviewTarget: null);

            Assert.True(queue.TrySchedule(
                request,
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out queuedItem,
                out _));

            var serialized = JObject.FromObject(Assert.Single(state.QueuedFollowUpRecoveries));
            var restored = Assert.IsType<CopilotQueuedFollowUpRecoveryRecord>(
                serialized.ToObject<CopilotQueuedFollowUpRecoveryRecord>());
            var context = Assert.IsType<CopilotQueuedFollowUpHostContext>(restored.HostContext);
            Assert.Equal(capturedDirectory, context.SolutionDirectoryPath);
            Assert.Equal(activeDocumentPath, context.ActiveDocumentPath);
            Assert.Equal(referenceDirectory, Assert.Single(context.AdditionalReadRootPaths));
            Assert.Equal("device-service:42", context.LiveContext?.SourceId);
            Assert.Equal("Status: offline\nUpdated: now", Assert.Single(context.LiveContext!.SnapshotItems).Content);
            Assert.True(restored.TryGetNormalized(out _, out _, out var composerState));
            Assert.True(restored.CanResumeAfterRestart(composerState));
            Assert.True(restored.TryCreateHostContext([], string.Empty, out var recoveredContext));
            Assert.Equal("device-service:42", recoveredContext?.LiveContext?.SourceId);
        }
        finally
        {
            if (queuedItem != null)
                busyHost.Host.RequestCancel(queuedItem.RunId);
            await busyHost.CompleteAsync();
            Directory.Delete(capturedDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ChangedSubscriberFailureCannotUndoCommittedFollowUp()
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);
        var laterObserverCalls = 0;
        queue.Changed += static (_, _) => throw new InvalidOperationException("observer failed");
        queue.Changed += (_, _) => laterObserverCalls++;
        CopilotQueuedFollowUp? queuedItem = null;

        try
        {
            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "continue once"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out queuedItem,
                out var admission));

            Assert.True(admission.IsAllowed);
            Assert.Equal(1, laterObserverCalls);
            Assert.Same(queuedItem, Assert.Single(queue.Items));
            Assert.Equal(queuedItem!.RunId, Assert.Single(state.QueuedFollowUpRecoveries).RunId);
            Assert.Contains(busyHost.Host.QueuedRuns, run => run.Id == queuedItem.RunId);
        }
        finally
        {
            if (queuedItem != null)
                busyHost.Host.RequestCancel(queuedItem.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Fact]
    public async Task LocalCommandRecoveryPersistsItsExecutionKind()
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);
        CopilotQueuedFollowUp? queuedItem = null;

        try
        {
            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "/status", isLocalCommand: true),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out queuedItem,
                out _));

            Assert.True(queuedItem!.IsLocalCommand);
            var recovery = Assert.Single(state.QueuedFollowUpRecoveries);
            Assert.True(recovery.IsLocalCommand);
            Assert.True(recovery.ResumeAfterRestart);
            Assert.True(JObject.FromObject(recovery)[nameof(CopilotQueuedFollowUpRecoveryRecord.IsLocalCommand)]?.Value<bool>());
        }
        finally
        {
            if (queuedItem != null)
                busyHost.Host.RequestCancel(queuedItem.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Fact]
    public async Task AutomaticGoalContinuationPersistsItsGoalIdentity()
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);
        CopilotQueuedFollowUp? queuedItem = null;

        try
        {
            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "continue goal", goalId: "goal-1"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out queuedItem,
                out _));

            var recovery = Assert.Single(state.QueuedFollowUpRecoveries);
            var recoveryDocument = JObject.FromObject(recovery);
            Assert.Equal("goal-1", recoveryDocument[nameof(CopilotQueuedFollowUp.GoalId)]?.Value<string>());
            Assert.False(recovery.ResumeAfterRestart);
        }
        finally
        {
            if (queuedItem != null)
                busyHost.Host.RequestCancel(queuedItem.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Fact]
    public async Task ExplicitGoalStartIsGoalBoundAndRemainsDurableAcrossRestart()
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);
        CopilotQueuedFollowUp? queuedItem = null;

        try
        {
            Assert.True(queue.TrySchedule(
                CreateRequest(
                    "conversation-1",
                    "start revised goal",
                    goalId: "goal-1",
                    automaticGoalContinuation: false),
                runNext: true,
                static (_, _) => Task.CompletedTask,
                out queuedItem,
                out _));

            Assert.NotNull(queuedItem);
            Assert.True(queuedItem.IsGoalBound);
            Assert.False(queuedItem.IsAutomaticGoalContinuation);
            var recovery = Assert.Single(state.QueuedFollowUpRecoveries);
            Assert.Equal("goal-1", recovery.GoalId);
            Assert.False(recovery.AutomaticGoalContinuation);
            Assert.True(recovery.ResumeAfterRestart);
        }
        finally
        {
            if (queuedItem != null)
                busyHost.Host.RequestCancel(queuedItem.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Theory]
    [InlineData("/status")]
    [InlineData("/plan task")]
    [InlineData("/unknown")]
    public async Task GoalContinuationLookupMatchesGoalIdentityAndKeepsUserFollowUpsEligible(string localCommand)
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);

        try
        {
            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "continue old goal", goalId: "goal-old"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out _,
                out _));

            Assert.True(queue.HasContinuationForGoal("conversation-1", "goal-old"));
            Assert.False(queue.HasContinuationForGoal("conversation-1", "goal-new"));

            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", localCommand, isLocalCommand: true),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out _,
                out _));

            Assert.False(queue.HasContinuationForGoal("conversation-1", "goal-new"));

            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "user queued follow-up"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out _,
                out _));

            Assert.True(queue.HasContinuationForGoal("conversation-1", "goal-new"));
        }
        finally
        {
            foreach (var queuedItem in queue.Items.ToArray())
                busyHost.Host.RequestCancel(queuedItem.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Fact]
    public async Task CancellingAutomaticGoalContinuationsPreservesUserAndOtherConversationWork()
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);

        try
        {
            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "automatic target", goalId: "goal-1"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out var automaticTarget,
                out _));
            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "user target"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out var userTarget,
                out _));
            var automaticOther = CreateRequest(
                "conversation-2",
                "automatic other",
                goalId: "goal-2").Create("restored-run-other");
            var otherRecovery = CreateRecovery(automaticOther.RunId, automaticOther.ConversationId);
            otherRecovery.GoalId = automaticOther.GoalId;
            state.QueuedFollowUpRecoveries.Add(otherRecovery);
            Assert.True(queue.TryRestore(
                automaticOther,
                static (_, _) => Task.CompletedTask,
                allowAutomaticDispatch: true));

            Assert.Equal(1, queue.CancelAutomaticGoalContinuations("conversation-1"));

            Assert.Equal(
                [userTarget!.RunId, automaticOther.RunId],
                queue.Items.Select(item => item.RunId));
            Assert.Equal(
                [userTarget.RunId, automaticOther.RunId],
                state.QueuedFollowUpRecoveries.Select(record => record.RunId));
            Assert.DoesNotContain(queue.Items, item => item.RunId == automaticTarget!.RunId);
        }
        finally
        {
            foreach (var queuedItem in queue.Items.ToArray())
                busyHost.Host.RequestCancel(queuedItem.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Fact]
    public async Task MovingFollowUpKeepsHostProjectionAndRecoveryInTheSameOrder()
    {
        var state = new CopilotChatState();
        var busyHost = await StartBusyHostAsync("conversation-1");
        var queue = new CopilotQueuedFollowUpCoordinator(state, busyHost.Host);
        ForwardHostChanges(busyHost.Host, queue);
        CopilotQueuedFollowUp? first = null;
        CopilotQueuedFollowUp? second = null;

        try
        {
            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "first"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out first,
                out _));
            Assert.True(queue.TrySchedule(
                CreateRequest("conversation-1", "second"),
                runNext: false,
                static (_, _) => Task.CompletedTask,
                out second,
                out _));

            Assert.True(queue.TryMove(second!.RunId, offset: -1));

            var expectedOrder = new[] { second.RunId, first!.RunId };
            Assert.Equal(expectedOrder, busyHost.Host.QueuedRuns.Select(run => run.Id));
            Assert.Equal(expectedOrder, queue.Items.Select(item => item.RunId));
            Assert.Equal(expectedOrder, state.QueuedFollowUpRecoveries.Select(record => record.RunId));
            Assert.Equal([1, 2], queue.Items.Select(item => item.QueuePosition));
        }
        finally
        {
            if (first != null)
                busyHost.Host.RequestCancel(first.RunId);
            if (second != null)
                busyHost.Host.RequestCancel(second.RunId);
            await busyHost.CompleteAsync();
        }
    }

    [Fact]
    public async Task StartedFollowUpLeavesRecoveryUntilExecutionCommitsIt()
    {
        var state = new CopilotChatState();
        var host = new CopilotAgentTaskHost();
        var queue = new CopilotQueuedFollowUpCoordinator(state, host);
        var activeStarted = NewSignal();
        var releaseActive = NewSignal();
        var followUpStarted = NewSignal();
        var releaseFollowUp = NewSignal();
        CopilotHostedAgentRun? followUpRun = null;

        ForwardHostChanges(host, queue);
        var activeRun = host.Start(
            "conversation-1",
            CopilotAgentMode.Auto,
            async _ =>
            {
                activeStarted.TrySetResult();
                await releaseActive.Task;
            });
        await activeStarted.Task.WaitAsync(TestTimeout);

        Assert.True(queue.TrySchedule(
            CreateRequest("conversation-1", "start later"),
            runNext: false,
            async (run, _) =>
            {
                followUpRun = run;
                followUpStarted.TrySetResult();
                await releaseFollowUp.Task;
            },
            out var queuedItem,
            out _));

        try
        {
            releaseActive.TrySetResult();
            await followUpStarted.Task.WaitAsync(TestTimeout);
            await activeRun.Completion.WaitAsync(TestTimeout);

            Assert.Empty(queue.Items);
            Assert.False(queue.TryGet(queuedItem!.RunId, out _));
            Assert.Equal(queuedItem.RunId, Assert.Single(state.QueuedFollowUpRecoveries).RunId);
        }
        finally
        {
            releaseActive.TrySetResult();
            releaseFollowUp.TrySetResult();
            if (!activeRun.Completion.IsCompleted)
                await activeRun.Completion.WaitAsync(TestTimeout);
            if (followUpRun != null)
                await followUpRun.Completion.WaitAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task ShutdownCompletionRemovesProjectionButPreservesRecovery()
    {
        var state = new CopilotChatState();
        var host = new CopilotAgentTaskHost();
        var queue = new CopilotQueuedFollowUpCoordinator(state, host);
        var activeStarted = NewSignal();
        ForwardHostChanges(host, queue);
        var activeRun = host.Start(
            "conversation-1",
            CopilotAgentMode.Auto,
            async run =>
            {
                activeStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, run.CancellationToken);
            });
        await activeStarted.Task.WaitAsync(TestTimeout);

        Assert.True(queue.TrySchedule(
            CreateRequest("conversation-1", "resume after restart"),
            runNext: false,
            static (_, _) => Task.CompletedTask,
            out var queuedItem,
            out _));
        var queuedRun = Assert.Single(host.QueuedRuns);

        queue.BeginShutdown();
        host.Shutdown();

        Assert.Empty(queue.Items);
        Assert.Equal(queuedItem!.RunId, Assert.Single(state.QueuedFollowUpRecoveries).RunId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await queuedRun.Completion.WaitAsync(TestTimeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await activeRun.Completion.WaitAsync(TestTimeout));
    }

    [Fact]
    public void RemovingConversationRecoveriesDoesNotAffectOtherConversations()
    {
        var retained = CreateRecovery("run-b", "conversation-b");
        var state = new CopilotChatState
        {
            QueuedFollowUpRecoveries =
            [
                CreateRecovery("run-a-1", "conversation-a"),
                retained,
                CreateRecovery("run-a-2", "conversation-a"),
            ],
        };
        var queue = new CopilotQueuedFollowUpCoordinator(state, new CopilotAgentTaskHost());

        Assert.True(queue.RemoveRecoveriesForConversation("conversation-a"));

        Assert.Same(retained, Assert.Single(state.QueuedFollowUpRecoveries));
        Assert.False(queue.RemoveRecoveriesForConversation("conversation-a"));
    }

    private static CopilotQueuedFollowUpRequest CreateRequest(
        string conversationId,
        string prompt,
        string goalId = "",
        bool? automaticGoalContinuation = null,
        bool isLocalCommand = false) => new(
        conversationId,
        "Conversation",
        prompt,
        CopilotAgentMode.Auto,
        CopilotProfileConfig.CreateDefault(),
        new CopilotAgentHostContextSnapshot("", "", []),
        AgentSkillReference: null,
        new CopilotTurnRuntimeConfigSnapshot(new CopilotAgentDefaultsConfig(), []),
        WorkspaceReviewTarget: null,
        GoalId: goalId,
        AutomaticGoalContinuation: automaticGoalContinuation,
        IsLocalCommand: isLocalCommand);

    private static CopilotQueuedFollowUpRecoveryRecord CreateRecovery(
        string runId,
        string conversationId) => new()
        {
            RunId = runId,
            ConversationId = conversationId,
            ComposerState = CopilotComposerStash.Capture(
                "prompt",
                "prompt".Length,
                CopilotAgentMode.Auto,
                []),
        };

    private static async Task<BusyHost> StartBusyHostAsync(string conversationId)
    {
        var host = new CopilotAgentTaskHost();
        var started = NewSignal();
        var release = NewSignal();
        var activeRun = host.Start(
            conversationId,
            CopilotAgentMode.Auto,
            async _ =>
            {
                started.TrySetResult();
                await release.Task;
            });
        await started.Task.WaitAsync(TestTimeout);
        return new BusyHost(host, activeRun, release);
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void ForwardHostChanges(
        CopilotAgentTaskHost host,
        CopilotQueuedFollowUpCoordinator queue)
    {
        host.Changed += (_, args) => queue.HandleTaskHostChanged(args);
    }

    private sealed record BusyHost(
        CopilotAgentTaskHost Host,
        CopilotHostedAgentRun ActiveRun,
        TaskCompletionSource Release)
    {
        public async Task CompleteAsync()
        {
            Release.TrySetResult();
            await ActiveRun.Completion.WaitAsync(TestTimeout);
        }
    }
}
