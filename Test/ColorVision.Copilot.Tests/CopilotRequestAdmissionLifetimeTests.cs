using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ColorVision.Solution;
using Newtonsoft.Json.Linq;

namespace ColorVision.Copilot.Tests;

[Collection(CopilotChatViewModelProfileIsolationFixture.Name)]
public sealed class CopilotRequestAdmissionLifetimeTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void DeletingThePreviousImageOwnerPreservesAnImageAlreadyAdmittedForAnotherConversation()
    {
        StaTest.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("CopilotAdmissionLifetime-").FullName;
            var sourcePath = Path.Combine(root, "source.png");
            CreateImage(sourcePath);
            var store = new CopilotChatStateStore(root);
            var originalAttachment = CopilotAttachmentItem.CreateImage(sourcePath);
            var storedAttachment = Assert.Single(CopilotImageAttachmentAdmission.PersistAsync(
                [originalAttachment], store.AttachmentDirectoryPath, CancellationToken.None)
                .WaitAsync(TestTimeout).GetAwaiter().GetResult());
            var managedPath = storedAttachment.Value;
            Assert.NotEqual(sourcePath, managedPath);
            Assert.True(File.Exists(managedPath));
            var profile = new CopilotProfileConfig
            {
                Id = "shared-image-admission-profile", Name = "Shared image admission",
                VendorType = CopilotVendorType.Custom, ProviderType = CopilotProviderType.OpenAICompatible,
                ApiKey = "shared-image-admission-test-key", BaseUrl = "https://unit.test/v1",
                Model = "shared-image-admission-model", SupportsImageInput = true,
            };
            var previousOwner = CopilotConversationRecord.CreateEmpty(profile.Id, profile.DisplayLabel);
            previousOwner.Attachments.Add(storedAttachment);
            var sending = CopilotConversationRecord.CreateEmpty(profile.Id, profile.DisplayLabel);
            sending.DraftText = "Inspect the image captured for this conversation.";
            sending.DraftRequestMode = CopilotAgentMode.Chat;
            sending.Attachments.Add(originalAttachment);
            store.Save(new CopilotChatState
            {
                ActiveConversationId = sending.Id, ActiveProfileId = profile.Id,
                Conversations = [previousOwner, sending],
            });
            var config = new CopilotConfig
            {
                SchemaVersion = CopilotConfig.CurrentSchemaVersion,
                McpBearerToken = "shared-image-admission-test-token", Profiles = [profile],
            };
            using var solutionScope = new IsolatedSolutionManagerScope();
            var runtime = new RecordingTurnRuntime();
            var viewModel = new CopilotChatViewModel(new CopilotChatService(), store, config, runtime, new CopilotAgentTaskHost());
            previousOwner = viewModel.Conversations.Single(item => item.Id == previousOwner.Id);
            sending = viewModel.Conversations.Single(item => item.Id == sending.Id);
            using var context = new PausedAdmissionSynchronizationContext();
            var previousContext = SynchronizationContext.Current;
            Task? operation = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                operation = InvokeTask(viewModel, "SendAsync", [], Type.EmptyTypes);
                Assert.True(context.WaitForCallback(TestTimeout));
                Assert.False(operation.IsCompleted);
                Assert.False(viewModel.IsBusy);
                Assert.Empty(runtime.Requests);
                Assert.Equal(sourcePath, Assert.Single(sending.Attachments).Value);
                Assert.Equal(managedPath, Assert.Single(Directory.GetFiles(store.AttachmentDirectoryPath, "image-*.png")));

                SynchronizationContext.SetSynchronizationContext(previousContext);
                Assert.True(viewModel.DeleteConversationCommand.CanExecute(previousOwner));
                // This is the production handler after native confirmation; its real
                // persistence barrier must finish before it attempts image cleanup.
                InvokeTask(viewModel, "DeleteConfirmedConversationAsync", [previousOwner], [typeof(CopilotConversationRecord)])
                    .WaitAsync(TestTimeout).GetAwaiter().GetResult();
                Assert.DoesNotContain(previousOwner, viewModel.Conversations);
                Assert.DoesNotContain(store.Load().Conversations, item => item.Id == previousOwner.Id);
                Assert.True(File.Exists(managedPath), "Image admission already owns this shared managed image before its UI continuation resumes.");

                SynchronizationContext.SetSynchronizationContext(context);
                context.Complete(operation);
                operation.GetAwaiter().GetResult();
                SynchronizationContext.SetSynchronizationContext(previousContext);
                var request = Assert.Single(runtime.Requests);
                Assert.Equal(sending.Id, request.ConversationId);
                Assert.Equal(managedPath, Assert.Single(request.HostContext.Attachments).Value);
                var userMessage = Assert.Single(sending.Messages, message => message.IsUser);
                Assert.Equal(managedPath, Assert.Single(userMessage.Attachments).Value);
                Assert.Single(CopilotImagePayloadLoader.LoadAsync(request.HostContext.Attachments, CancellationToken.None)
                    .WaitAsync(TestTimeout).GetAwaiter().GetResult());
                Assert.Single(CopilotImagePayloadLoader.LoadAsync(userMessage.Attachments, CancellationToken.None)
                    .WaitAsync(TestTimeout).GetAwaiter().GetResult());
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(context);
                if (operation is { IsCompleted: false })
                    context.Complete(operation);
                SynchronizationContext.SetSynchronizationContext(previousContext);
                viewModel.Dispose();
                var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
                Assert.True(string.Equals(Path.GetDirectoryName(fullRoot), tempRoot, StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(fullRoot).StartsWith("CopilotAdmissionLifetime-", StringComparison.Ordinal),
                    "Refusing to delete a directory outside this test's temporary root.");
                Directory.Delete(fullRoot, recursive: true);
            }
        }, TimeSpan.FromSeconds(30), "Shared image admission and deletion did not finish.");
    }

    [Theory]
    [InlineData("source")]
    [InlineData("title")]
    [InlineData("new-source")]
    [InlineData("unchanged")]
    public void RefreshingContextDuringImageAdmissionPreservesTheNewDraftAttachment(string update)
    {
        StaTest.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("CopilotAdmissionLifetime-").FullName;
            var sourcePath = Path.Combine(root, "source.png");
            var storePath = Path.Combine(root, "attachments");
            CreateImage(sourcePath);
            var profile = new CopilotProfileConfig
            {
                Id = "context-admission-profile", Name = "Context admission",
                VendorType = CopilotVendorType.Custom, ProviderType = CopilotProviderType.OpenAICompatible,
                ApiKey = "context-admission-test-key", BaseUrl = "https://unit.test/v1",
                Model = "context-admission-model", SupportsImageInput = true,
            };
            const string prompt = "Inspect the captured image and measurement.";
            var conversation = CopilotConversationRecord.CreateEmpty(profile.Id, profile.DisplayLabel);
            conversation.Attachments.Add(CopilotAttachmentItem.CreateImage(sourcePath));
            var state = new CopilotChatState
            {
                ActiveConversationId = conversation.Id, ActiveProfileId = profile.Id,
                Conversations = [conversation],
            };
            var config = new CopilotConfig
            {
                SchemaVersion = CopilotConfig.CurrentSchemaVersion,
                McpBearerToken = "context-admission-test-token", Profiles = [profile],
            };
            using var solutionScope = new IsolatedSolutionManagerScope();
            var runtime = new RecordingTurnRuntime();
            using var viewModel = new CopilotChatViewModel(new CopilotChatService(),
                new InMemoryStateStore(state, storePath), config, runtime, new CopilotAgentTaskHost());
            var sourceId = update == "title" ? null : "measurement-context";
            var queued = viewModel.QueueExternalPrompt(prompt, startNewConversation: false,
                mode: CopilotAgentMode.Chat, contextAttachmentTitle: "Measurement snapshot",
                contextAttachmentSourceId: sourceId,
                contextAttachmentItems: [new CopilotContextItem { Title = "Measurement", Content = "Original measured result" }]);
            Assert.True(queued.Accepted);
            using var context = new PausedAdmissionSynchronizationContext();
            var previousContext = SynchronizationContext.Current;
            Task? operation = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                operation = InvokeTask(viewModel, "SendAsync", [], Type.EmptyTypes);
                Assert.True(context.WaitForCallback(TestTimeout));
                Assert.False(operation.IsCompleted);
                Assert.False(viewModel.IsBusy);
                Assert.Single(Directory.GetFiles(storePath, "image-*.png"));
                Assert.Empty(runtime.Requests);

                if (update != "unchanged")
                {
                    queued = viewModel.QueueExternalPrompt(prompt, startNewConversation: false,
                        mode: CopilotAgentMode.Chat, contextAttachmentTitle: "Measurement snapshot",
                        contextAttachmentSourceId: update == "new-source" ? "other-measurement-context" : sourceId,
                        contextAttachmentItems: [new CopilotContextItem { Title = "Measurement", Content = "New measured result" }]);
                    Assert.True(queued.Accepted);
                    Assert.Equal(prompt, viewModel.InputText);
                }

                context.Complete(operation);
                operation.GetAwaiter().GetResult();

                var request = Assert.Single(runtime.Requests);
                var sentContext = Assert.Single(request.HostContext.Attachments, item => item.Type == CopilotAttachmentType.Context);
                Assert.Contains("Original measured result", sentContext.Value, StringComparison.Ordinal);
                Assert.DoesNotContain("New measured result", sentContext.Value, StringComparison.Ordinal);
                var sentMessage = Assert.Single(conversation.Messages, message => message.IsUser);
                Assert.Equal(sentContext.Value, Assert.Single(sentMessage.Attachments, item => item.Type == CopilotAttachmentType.Context).Value);
                Assert.Empty(viewModel.InputText);
                if (update == "unchanged")
                {
                    Assert.Empty(conversation.Attachments);
                }
                else
                {
                    var retained = Assert.Single(conversation.Attachments);
                    Assert.Equal(CopilotAttachmentType.Context, retained.Type);
                    Assert.Contains("New measured result", retained.Value, StringComparison.Ordinal);
                    Assert.DoesNotContain("Original measured result", retained.Value, StringComparison.Ordinal);
                }
            }
            finally
            {
                if (operation is { IsCompleted: false })
                    context.Complete(operation);
                SynchronizationContext.SetSynchronizationContext(previousContext);
                viewModel.Dispose();
                var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
                Assert.True(string.Equals(Path.GetDirectoryName(fullRoot), tempRoot, StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(fullRoot).StartsWith("CopilotAdmissionLifetime-", StringComparison.Ordinal));
                Directory.Delete(fullRoot, recursive: true);
            }
        }, TimeSpan.FromSeconds(30), "The admission-lifetime STA test did not finish.");
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("switch")]
    [InlineData("switch-profile")]
    [InlineData("switch-feedback")]
    [InlineData("select-profile")]
    [InlineData("edit-model")]
    [InlineData("clear-key")]
    public void AutomaticCompactionUsesTheAdmittedConversationAndProfile(string transition)
    {
        StaTest.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("CopilotAdmissionLifetime-").FullName;
            var sourcePath = Path.Combine(root, "source.png");
            var storePath = Path.Combine(root, "attachments");
            CreateImage(sourcePath);
            var profile = new CopilotProfileConfig
            {
                Id = "origin-profile",
                Name = "Origin profile",
                VendorType = CopilotVendorType.Custom,
                ProviderType = CopilotProviderType.OpenAICompatible,
                ApiKey = "admission-lifetime-test-key",
                BaseUrl = "https://unit.test/v1",
                Model = "origin-model",
                SupportsImageInput = true,
            };
            var otherProfile = profile.Clone();
            otherProfile.Id = "other-profile";
            otherProfile.Model = "other-model";
            var origin = CopilotConversationRecord.CreateEmpty(profile.Id, profile.DisplayLabel);
            origin.DraftText = "Inspect the captured image";
            origin.DraftRequestMode = CopilotAgentMode.Chat;
            origin.Attachments.Add(CopilotAttachmentItem.CreateImage(sourcePath));
            var other = CopilotConversationRecord.CreateEmpty(
                transition == "switch-profile" ? otherProfile.Id : profile.Id, "Other profile");
            other.DraftText = "Unrelated draft";
            foreach (var conversation in new[] { origin, other })
            {
                var marker = ReferenceEquals(conversation, origin) ? "origin-history" : "other-history";
                for (var turn = 0; turn < 4; turn++)
                {
                    conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User,
                        marker + " question " + turn + new string('u', 300)));
                    conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.Assistant,
                        marker + " answer " + turn + new string('a', 300)));
                }
            }
            var otherMessages = other.Messages.ToArray();
            var config = new CopilotConfig
            {
                SchemaVersion = CopilotConfig.CurrentSchemaVersion,
                McpBearerToken = "admission-lifetime-test-token",
                Profiles = [profile, otherProfile],
                AgentDefaults = new CopilotAgentDefaultsConfig
                {
                    ContextWindowTokens = CopilotAgentTokenBudget.MinimumContextWindowTokens,
                    AutoCompactConversationHistory = true,
                    AutoCompactThresholdPercent = 50,
                },
            };
            var state = new CopilotChatState
            {
                ActiveConversationId = origin.Id,
                ActiveProfileId = profile.Id,
                Conversations = [origin, other],
            };
            using var solutionScope = new IsolatedSolutionManagerScope();
            var runtime = new RecordingTurnRuntime();
            using var handler = new CompactionHandler();
            using var client = new HttpClient(handler);
            using var viewModel = new CopilotChatViewModel(
                new CopilotChatService(client), new InMemoryStateStore(state, storePath), config,
                runtime, new CopilotAgentTaskHost());
            using var context = new PausedAdmissionSynchronizationContext();
            var previousContext = SynchronizationContext.Current;
            Task? operation = null;
            var expectedOtherDraft = other.DraftText;
            (string Title, string Text)? expectedOtherFeedback = null;
            (string Title, string Text)? feedbackWhenCompactionStarted = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                operation = InvokeTask(viewModel, "SendAsync", [], Type.EmptyTypes);
                Assert.True(context.WaitForCallback(TestTimeout));
                Assert.False(operation.IsCompleted);
                Assert.Single(Directory.GetFiles(storePath, "image-*.png"));
                Assert.Empty(handler.Payloads);
                if (transition.StartsWith("switch", StringComparison.Ordinal))
                    Assert.True(viewModel.TrySelectConversation(other.Id));
                else if (transition == "select-profile")
                    viewModel.SelectedProfile = otherProfile;
                else if (transition == "edit-model")
                    profile.Model = "changed-model";
                else if (transition == "clear-key")
                    profile.ApiKey = string.Empty;
                if (transition == "switch-feedback")
                {
                    viewModel.InputText = "/help";
                    Assert.True(viewModel.SendCommand.CanExecute(null));
                    viewModel.SendCommand.Execute(null);
                    Assert.StartsWith("/help", viewModel.LocalCommandResultTitle, StringComparison.Ordinal);
                    expectedOtherDraft = other.DraftText;
                    expectedOtherFeedback = (viewModel.LocalCommandResultTitle, viewModel.LocalCommandResultText);
                    handler.RequestObserved = () => feedbackWhenCompactionStarted =
                        (viewModel.LocalCommandResultTitle, viewModel.LocalCommandResultText);
                }

                context.Complete(operation);
                operation.GetAwaiter().GetResult();

                var payload = JObject.Parse(Assert.Single(handler.Payloads));
                Assert.Equal("origin-model", (string?)payload["model"]);
                Assert.Contains("origin-history", payload.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain("other-history", payload.ToString(), StringComparison.Ordinal);
                Assert.NotNull(origin.Compaction);
                Assert.Equal(1, origin.CompactionUsage?.RequestCount);
                Assert.Null(other.Compaction);
                Assert.Null(other.CompactionUsage);
                Assert.Equal(otherMessages, other.Messages.ToArray());
                var request = Assert.Single(runtime.Requests);
                Assert.Equal(origin.Id, request.ConversationId);
                Assert.Equal("origin-model", request.Profile.Model);
                Assert.Contains(request.HostContext.ConversationHistory.ModelMessages,
                    message => message.Content.Contains("Captured origin summary", StringComparison.Ordinal));
                Assert.Equal(expectedOtherDraft, other.DraftText);
                if (transition.StartsWith("switch", StringComparison.Ordinal))
                {
                    Assert.Same(other, viewModel.SelectedConversation);
                    Assert.Equal(expectedOtherDraft, viewModel.InputText);
                }
                else if (transition == "select-profile")
                {
                    Assert.Same(otherProfile, viewModel.SelectedProfile);
                    Assert.Equal(otherProfile.Id, origin.ProfileId);
                    Assert.Equal(otherProfile.DisplayLabel, origin.ProfileDisplayName);
                    Assert.Equal(otherProfile.Id, state.ActiveProfileId);
                    Assert.True(viewModel.TrySelectConversation(other.Id));
                    Assert.True(viewModel.TrySelectConversation(origin.Id));
                    Assert.Same(otherProfile, viewModel.SelectedProfile);
                }
                if (expectedOtherFeedback.HasValue)
                {
                    Assert.Equal(expectedOtherFeedback, feedbackWhenCompactionStarted);
                    Assert.Equal(expectedOtherFeedback.Value,
                        (viewModel.LocalCommandResultTitle, viewModel.LocalCommandResultText));
                }
            }
            finally
            {
                if (operation != null && !operation.IsCompleted)
                    context.Complete(operation);
                SynchronizationContext.SetSynchronizationContext(previousContext);
                viewModel.Dispose();
                var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
                Assert.True(string.Equals(Path.GetDirectoryName(fullRoot), tempRoot, StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(fullRoot).StartsWith("CopilotAdmissionLifetime-", StringComparison.Ordinal));
                Directory.Delete(fullRoot, recursive: true);
            }
        }, TimeSpan.FromSeconds(30), "The admission-lifetime STA test did not finish.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactionReservesTheSummaryPreambleWithinTheHistoryMessageBudget(bool fitsWithPreamble)
    {
        StaTest.Run(() =>
        {
            var profile = new CopilotProfileConfig
            {
                Id = "compaction-budget-profile", Name = "Compaction budget",
                VendorType = CopilotVendorType.Custom, ProviderType = CopilotProviderType.OpenAICompatible,
                ApiKey = "compaction-budget-test-key", BaseUrl = "https://unit.test/v1",
                Model = "compaction-budget-model", MaxTokens = 8_192,
            };
            var conversation = CopilotConversationRecord.CreateEmpty(profile.Id, profile.DisplayLabel);
            conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, new string('u', 15_000))
            {
                RequestMode = CopilotAgentMode.Auto,
            });
            var originalAnswer = new CopilotChatMessage(CopilotChatRole.Assistant, new string('a', 15_000))
            {
                RequestMode = CopilotAgentMode.Auto,
                AgentStopReason = CopilotAgentStopReason.Paused,
            };
            originalAnswer.MarkResponseInterrupted();
            conversation.Messages.Add(originalAnswer);
            conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, "Keep the recent request."));
            conversation.Messages.Add(new CopilotChatMessage(CopilotChatRole.Assistant, "Keep the recent answer."));
            var originalMessages = conversation.Messages.ToArray();
            var limits = CopilotConversationRequestBuilder.ResolveHistoryLimits(
                CopilotAgentTokenBudget.MinimumContextWindowTokens, profile.MaxTokens);
            var preambleWeight = CopilotTokenEstimator.EstimateTextWeight(
                CopilotConversationCompactionContext.CreateSummaryMessage(new CopilotConversationCompaction()).Content);
            var terminalEvidence = CopilotConversationCompactionTerminalEvidence.Capture([originalAnswer]);
            var hostContextWeight = CopilotTokenEstimator.EstimateTextWeight(
                CopilotConversationCompactionContext.CreateSummaryMessage(new CopilotConversationCompaction(), terminalEvidence).Content);
            var markers = CopilotConversationCompactionTerminalEvidence.ResponseInterruptedMarker + "\n"
                + CopilotConversationCompactionTerminalEvidence.FormatAgentMarker(CopilotAgentStopReason.Paused);
            var rawSummaryWeight = fitsWithPreamble
                ? limits.MaximumContentCharacters - checked((int)hostContextWeight)
                : limits.MaximumContentCharacters - checked((int)preambleWeight);
            var summary = new string('s', rawSummaryWeight - markers.Length - 1) + "\n" + markers;
            Assert.True(CopilotTokenEstimator.EstimateTextWeight(summary) <= limits.MaximumContentCharacters);
            Assert.Equal(fitsWithPreamble, CopilotConversationCompactionContext.EstimateSummaryWeight(summary, terminalEvidence)
                <= limits.MaximumContentCharacters);
            var config = new CopilotConfig
            {
                SchemaVersion = CopilotConfig.CurrentSchemaVersion,
                McpBearerToken = "compaction-budget-test-token", Profiles = [profile],
                AgentDefaults = new CopilotAgentDefaultsConfig
                {
                    ContextWindowTokens = CopilotAgentTokenBudget.MinimumContextWindowTokens,
                    AutoCompactConversationHistory = false,
                },
            };
            var state = new CopilotChatState
            {
                ActiveConversationId = conversation.Id, ActiveProfileId = profile.Id,
                Conversations = [conversation],
            };
            using var solutionScope = new IsolatedSolutionManagerScope();
            using var handler = new CompactionHandler(summary);
            using var client = new HttpClient(handler);
            using var viewModel = new CopilotChatViewModel(new CopilotChatService(client),
                new InMemoryStateStore(state, Path.GetTempPath()), config,
                new RecordingTurnRuntime(), new CopilotAgentTaskHost());
            var compact = typeof(CopilotChatViewModel).GetMethod(
                "CompactConversationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var command = CopilotLocalCommandCatalog.FindExact("/compact");
            Assert.NotNull(command);
            using var context = new PausedAdmissionSynchronizationContext();
            var previousContext = SynchronizationContext.Current;
            Task<bool>? operation = null;
            bool applied;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                operation = Assert.IsAssignableFrom<Task<bool>>(compact.Invoke(viewModel,
                    [command, string.Empty, true, null, null, null, null, null, null]));
                context.Complete(operation);
                applied = operation.GetAwaiter().GetResult();
            }
            finally
            {
                if (operation is { IsCompleted: false })
                    context.Complete(operation);
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }

            Assert.Single(handler.Payloads);
            Assert.Equal(originalMessages, conversation.Messages.ToArray());
            Assert.Equal(1, conversation.CompactionUsage?.RequestCount);
            Assert.Equal(110, conversation.CompactionUsage?.Usage.TotalTokens);
            var outbound = CopilotConversationRequestBuilder.BuildChatHistoryAsync(
                CopilotConversationRequestBuilder.CaptureHistorySnapshot(conversation),
                "Continue the task.", attachments: null, limits, includeAttachmentContext: false, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (applied)
            {
                Assert.NotNull(conversation.Compaction);
                Assert.Equal(summary, conversation.Compaction.Summary);
                var retainedSummary = Assert.Single(outbound, message =>
                    message.Content.Contains("# Earlier conversation summary", StringComparison.Ordinal));
                Assert.Equal(CopilotConversationCompactionContext.CreateSummaryMessage(
                    conversation.Compaction, terminalEvidence).Content, retainedSummary.Content);
                Assert.Contains(markers, retainedSummary.Content, StringComparison.Ordinal);
                Assert.Equal(limits.MaximumContentCharacters,
                    CopilotTokenEstimator.EstimateTextWeight(retainedSummary.Content));
            }
            else
            {
                Assert.Null(conversation.Compaction);
                Assert.Contains("单条历史预算", viewModel.LocalCommandResultText, StringComparison.Ordinal);
            }
            Assert.Equal(fitsWithPreamble, applied);
        }, TimeSpan.FromSeconds(30), "The compaction message-budget STA test did not finish.");
    }

    private sealed class CompactionHandler(string summary = "Captured origin summary") : HttpMessageHandler
    {
        public List<string> Payloads { get; } = [];
        public Action? RequestObserved { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Payloads.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            RequestObserved?.Invoke();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JObject
                {
                    ["choices"] = new JArray(new JObject
                    {
                        ["message"] = new JObject { ["role"] = "assistant", ["content"] = summary },
                        ["finish_reason"] = "stop",
                    }),
                    ["usage"] = new JObject
                    {
                        ["prompt_tokens"] = 100, ["completion_tokens"] = 10, ["total_tokens"] = 110,
                    },
                }.ToString(), Encoding.UTF8, "application/json"),
            };
        }
    }

    [Theory]
    [InlineData(false, "delete")]
    [InlineData(false, "archive")]
    [InlineData(false, "dispose")]
    [InlineData(false, "switch")]
    [InlineData(false, "select-profile")]
    [InlineData(true, "delete")]
    [InlineData(true, "archive")]
    [InlineData(true, "dispose")]
    [InlineData(true, "switch")]
    [InlineData(true, "select-profile")]
    public void CompletedImageAdmissionHonorsCapturedConversationLifetime(bool retry, string transition)
    {
        StaTest.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("CopilotAdmissionLifetime-").FullName;
            var sourcePath = Path.Combine(root, "source.png");
            var storePath = Path.Combine(root, "attachments");
            CreateImage(sourcePath);
            var profile = new CopilotProfileConfig
            {
                Id = "image-profile",
                Name = "Image profile",
                VendorType = CopilotVendorType.Custom,
                ProviderType = CopilotProviderType.OpenAICompatible,
                ApiKey = "admission-lifetime-test-key",
                BaseUrl = "https://unit.test/v1",
                Model = "image-test-model",
                SupportsImageInput = true,
            };
            var laterProfile = profile.Clone();
            laterProfile.Id = "later-image-profile";
            laterProfile.Name = "Later selected profile";
            laterProfile.Model = "later-image-test-model";
            var origin = CopilotConversationRecord.CreateEmpty(profile.Id, profile.DisplayLabel);
            origin.Id = "origin-conversation";
            origin.DraftText = "Inspect the captured image";
            origin.DraftRequestMode = CopilotAgentMode.Chat;
            var other = CopilotConversationRecord.CreateEmpty(profile.Id, profile.DisplayLabel);
            other.Id = "other-conversation";
            other.DraftText = "Unrelated draft";
            var attachment = CopilotAttachmentItem.CreateImage(sourcePath);
            CopilotChatMessage? previousAssistant = null;
            if (retry)
            {
                origin.Messages.Add(new CopilotChatMessage(CopilotChatRole.User, origin.DraftText)
                {
                    RequestMode = CopilotAgentMode.Chat,
                    Attachments = [attachment],
                    AttachmentSnapshotCaptured = true,
                });
                previousAssistant = new CopilotChatMessage(CopilotChatRole.Assistant, "Previous answer");
                origin.Messages.Add(previousAssistant);
            }
            else
            {
                origin.Attachments.Add(attachment);
            }
            var config = new CopilotConfig
            {
                SchemaVersion = CopilotConfig.CurrentSchemaVersion,
                McpBearerToken = "admission-lifetime-test-token",
                Profiles = [profile, laterProfile],
            };
            var state = new CopilotChatState
            {
                ActiveConversationId = origin.Id,
                ActiveProfileId = profile.Id,
                Conversations = [origin, other],
            };
            using var solutionScope = new IsolatedSolutionManagerScope();
            var runtime = new RecordingTurnRuntime();
            var taskHost = new CopilotAgentTaskHost();
            using var viewModel = new CopilotChatViewModel(
                new CopilotChatService(), new InMemoryStateStore(state, storePath), config, runtime, taskHost);
            using var context = new PausedAdmissionSynchronizationContext();
            var previousContext = SynchronizationContext.Current;
            Task? operation = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                operation = retry
                    ? InvokeTask(viewModel, "RetryMessageAsync", [previousAssistant, true],
                        [typeof(CopilotChatMessage), typeof(bool)])
                    : InvokeTask(viewModel, "SendAsync", [], Type.EmptyTypes);

                // This is the actual admission continuation: the source has been read,
                // validated, and copied by PersistAsync, but the UI has not resumed yet.
                Assert.True(context.WaitForCallback(TestTimeout), "Image admission did not post its UI continuation.");
                Assert.False(operation.IsCompleted);
                var storedPath = Assert.Single(Directory.GetFiles(storePath, "image-*.png"));
                Assert.True(File.ReadAllBytes(sourcePath).SequenceEqual(File.ReadAllBytes(storedPath)));
                Assert.Empty(runtime.Requests);
                Assert.False(viewModel.IsBusy);
                Assert.True(viewModel.DeleteConversationCommand.CanExecute(origin));
                var messagesBeforeTransition = origin.Messages.ToArray();

                if (transition == "dispose")
                {
                    viewModel.Dispose();
                }
                else if (transition == "select-profile")
                {
                    Assert.True(viewModel.CanSelectProfile);
                    viewModel.SelectedProfile = laterProfile;
                }
                else
                {
                    if (transition == "delete")
                        Assert.True(viewModel.Conversations.Remove(origin));
                    else if (transition == "archive")
                        origin.IsArchived = true;
                    Assert.True(viewModel.TrySelectConversation(other.Id));
                }

                var messageMutationsAfterTransition = 0;
                origin.Messages.CollectionChanged += (_, _) => messageMutationsAfterTransition++;
                context.Complete(operation);
                operation.GetAwaiter().GetResult();

                if (transition is "switch" or "select-profile")
                {
                    var request = Assert.Single(runtime.Requests);
                    Assert.Equal(origin.Id, request.ConversationId);
                    Assert.Equal(profile.Id, request.Profile.Id);
                    Assert.Equal(profile.Model, request.Profile.Model);
                    Assert.Equal("Inspect the captured image", request.UserText);
                    Assert.Equal(storedPath, Assert.Single(request.HostContext.Attachments).Value);
                    Assert.True(messageMutationsAfterTransition > 0);
                    Assert.Equal(2, origin.Messages.Count);
                    if (transition == "switch")
                    {
                        Assert.Same(other, viewModel.SelectedConversation);
                        Assert.Equal("Unrelated draft", viewModel.InputText);
                    }
                    else
                    {
                        Assert.Same(origin, viewModel.SelectedConversation);
                        Assert.Same(laterProfile, viewModel.SelectedProfile);
                        Assert.Equal(laterProfile.Id, origin.ProfileId);
                        Assert.Equal(laterProfile.DisplayLabel, origin.ProfileDisplayName);
                        Assert.Equal(laterProfile.Id, state.ActiveProfileId);
                        Assert.True(viewModel.TrySelectConversation(other.Id));
                        Assert.True(viewModel.TrySelectConversation(origin.Id));
                        Assert.Same(laterProfile, viewModel.SelectedProfile);
                    }
                }
                else
                {
                    Assert.Empty(runtime.Requests);
                    Assert.Equal(0, messageMutationsAfterTransition);
                    Assert.Equal(messagesBeforeTransition, origin.Messages.ToArray());
                }
                Assert.Empty(other.Messages);
                Assert.Equal("Unrelated draft", other.DraftText);
                Assert.Null(taskHost.ActiveRun);
                Assert.Empty(taskHost.QueuedRuns);
            }
            finally
            {
                if (operation != null && !operation.IsCompleted)
                    context.Complete(operation);
                SynchronizationContext.SetSynchronizationContext(previousContext);
                viewModel.Dispose();
                var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
                Assert.True(
                    string.Equals(Path.GetDirectoryName(fullRoot), tempRoot, StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(fullRoot).StartsWith("CopilotAdmissionLifetime-", StringComparison.Ordinal),
                    "Refusing to delete a directory outside this test's temporary root.");
                Directory.Delete(fullRoot, recursive: true);
            }
        }, TimeSpan.FromSeconds(30), "The admission-lifetime STA test did not finish.");
    }

    private static Task InvokeTask(
        CopilotChatViewModel viewModel,
        string name,
        object?[] arguments,
        Type[] parameterTypes)
    {
        var method = typeof(CopilotChatViewModel).GetMethod(
            name, BindingFlags.Instance | BindingFlags.NonPublic, parameterTypes);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task>(method.Invoke(viewModel, arguments));
    }

    private static void CreateImage(string path)
    {
        // A real, bounded PNG keeps the asynchronous disk admission observable without
        // sleeps, fake persistence gates, or changing the production admission service.
        const int dimension = 1_024;
        var pixels = new byte[dimension * dimension * 4];
        new Random(42).NextBytes(pixels);
        var image = BitmapSource.Create(
            dimension, dimension, 96, 96, PixelFormats.Bgra32, null, pixels, dimension * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Assert.InRange(stream.Length, 1, CopilotImagePayloadLoader.MaximumImageBytes);
    }

    private sealed class RecordingTurnRuntime : ICopilotTurnRuntime
    {
        public ConcurrentQueue<CopilotTurnRequest> Requests { get; } = new();

        public async IAsyncEnumerable<CopilotTurnEvent> RunAsync(
            CopilotTurnRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Enqueue(request);
            await Task.CompletedTask;
            yield return new CopilotTurnStartedEvent(request.TaskId, request.Mode);
            throw new InvalidOperationException("Expected admission-lifetime fixture failure.");
        }

        public CopilotSteeringAdmissionResult EnqueueSteeringMessage(string taskId, string message) =>
            new(CopilotSteeringAdmissionReason.RuntimeUnavailable);

        public bool TryEnqueueBackgroundShellCommandCompletion(CopilotBackgroundShellCommandSnapshot snapshot) => false;

        public bool TryEnqueueBackgroundShellCommandOutput(CopilotBackgroundShellOutputMonitorEventArgs eventArgs) => false;

        public bool TryAnswerUserQuestion(string taskId, string requestId, string answer) => false;

        public Task<CopilotWorkspaceRollbackActionResult> RequestWorkspaceRollbackAsync(
            CopilotWorkspaceRollbackActionRequest request,
            Action<CopilotAgentEvent> onEvent,
            CancellationToken cancellationToken) =>
            Task.FromException<CopilotWorkspaceRollbackActionResult>(new NotSupportedException());
    }

    private sealed class InMemoryStateStore(CopilotChatState state, string attachmentDirectoryPath)
        : ICopilotChatStateStore
    {
        public string AttachmentDirectoryPath => attachmentDirectoryPath;

        public CopilotChatState Load() => state;

        public void Save(CopilotChatState value) { }

        public CopilotChatStateSnapshot CaptureSnapshot(CopilotChatState value) => new(new JObject());

        public string Serialize(CopilotChatStateSnapshot snapshot) => "{}";

        public string Serialize(CopilotChatState value) => "{}";

        public Task SaveSerializedAsync(string serializedState, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public int CleanupOrphanedAttachments(CopilotChatState value) => 0;
    }

    private sealed class IsolatedSolutionManagerScope : IDisposable
    {
        private static readonly FieldInfo InstanceField = typeof(SolutionManager).GetField(
            "_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? _previous = InstanceField.GetValue(null);
        private readonly SolutionManager _replacement =
            (SolutionManager)RuntimeHelpers.GetUninitializedObject(typeof(SolutionManager));

        public IsolatedSolutionManagerScope() => InstanceField.SetValue(null, _replacement);

        public void Dispose()
        {
            if (ReferenceEquals(InstanceField.GetValue(null), _replacement))
                InstanceField.SetValue(null, _previous);
        }
    }

    private sealed class PausedAdmissionSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        private readonly AutoResetEvent _callbackPosted = new(false);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _callbacks.Enqueue((callback, state));
            _callbackPosted.Set();
        }

        public bool WaitForCallback(TimeSpan timeout) => _callbackPosted.WaitOne(timeout);

        public void Complete(Task operation)
        {
            var deadline = DateTime.UtcNow + TestTimeout;
            var waits = new[] { _callbackPosted, ((IAsyncResult)operation).AsyncWaitHandle };
            while (!operation.IsCompleted)
            {
                if (_callbacks.TryDequeue(out var callback))
                {
                    callback.Callback(callback.State);
                    continue;
                }
                var remaining = deadline - DateTime.UtcNow;
                Assert.True(remaining > TimeSpan.Zero, "The image-admission operation did not finish.");
                Assert.NotEqual(WaitHandle.WaitTimeout, WaitHandle.WaitAny(waits, remaining));
            }
        }

        public void Dispose() => _callbackPosted.Dispose();
    }
}
