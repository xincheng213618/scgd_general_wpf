#pragma warning disable MAAI001
#pragma warning disable CA1859
#pragma warning disable OPENAI001
#pragma warning disable SCME0001
using Anthropic;
using Anthropic.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIChatFinishReason = Microsoft.Extensions.AI.ChatFinishReason;

namespace ColorVision.Copilot
{
    public sealed partial class CopilotMicrosoftAgentFrameworkRuntime
    {
        internal static IChatClient CreateChatClient(CopilotProfileConfig profile)
        {
            if (profile.IsLocalCodex)
                return new CopilotCodexChatClient(profile);

            if (profile.ProviderType == CopilotProviderType.AnthropicCompatible)
            {
                var anthropicClient = new AnthropicClient(new ClientOptions
                {
                    ApiKey = profile.ApiKey,
                    BaseUrl = profile.BaseUrl.Trim().TrimEnd('/'),
                    HttpClient = CopilotProviderHttpTransport.CreateClient(profile.Id),
                    Handlers = CopilotAnthropicPromptCacheChatClient.IsOfficialEndpoint(profile)
                        ? [new CopilotAnthropicHttpErrorHandler(profile.ApiKey), new CopilotAnthropicEagerToolInputHandler()]
                        : [new CopilotAnthropicHttpErrorHandler(profile.ApiKey)],
                    // ColorVision owns bounded retries and accounts for every provider attempt.
                    MaxRetries = 0,
                });
                return CopilotAnthropicPromptCacheChatClient.WrapIfSupported(
                    CopilotDeepSeekAnthropicChatClient.WrapIfRequired(
                        anthropicClient.AsIChatClient(profile.Model, profile.MaxTokens), profile),
                    profile);
            }

            return CopilotOpenAiAgentChatClientFactory.Create(
                profile,
                CopilotProviderHttpTransport.CreateClient(profile.Id));
        }

        internal static ChatOptions BuildChatOptions(CopilotAgentRequest request, IList<AITool> tools)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Profile);
            var profile = request.Profile;
            var options = new ChatOptions
            {
                MaxOutputTokens = profile.MaxTokens,
                Temperature = CopilotReasoningRequestMapper.ShouldIncludeTemperature(profile) ? (float)profile.Temperature : null,
                Reasoning = BuildReasoningOptions(profile),
                Tools = tools,
            };
            ApplyProfileInstructions(profile, options, currentInstructions: null);
            ApplyCodexResponseOptions(request, options);
            return options;
        }

        internal static ChatOptions BuildFinalAnswerOptions(CopilotAgentRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Profile);
            var profile = request.Profile;
            var options = new ChatOptions
            {
                MaxOutputTokens = profile.MaxTokens,
                Temperature = CopilotReasoningRequestMapper.ShouldIncludeTemperature(profile) ? (float)profile.Temperature : null,
                Reasoning = BuildReasoningOptions(profile),
                Tools = Array.Empty<AITool>(),
            };
            ApplyProfileInstructions(profile, options,
                "You are the final-answer stage of ColorVision Agent. Business and framework tools are unavailable in this stage. Return only a supported user-facing answer based on the supplied evidence, and explicitly identify incomplete work instead of claiming success.\n"
                + UserOutputFormatInstruction);
            ApplyCodexResponseOptions(request, options);
            return options;
        }

        private static void ApplyProfileInstructions(CopilotProfileConfig profile, ChatOptions options, string? currentInstructions)
        {
            if (CopilotOpenAiRequestPolicy.UsesOpenAiDeveloperInstructionPrefix(profile))
            {
                options.AdditionalProperties = new()
                {
                    [CopilotStatelessResponsesHistoryChatClient.DeveloperInstructionPrefixKey] = profile.EffectiveSystemPrompt,
                };
                options.Instructions = currentInstructions;
                return;
            }

            options.Instructions = currentInstructions == null
                ? profile.EffectiveSystemPrompt : profile.EffectiveSystemPrompt + "\n\n" + currentInstructions;
        }

        // A non-streaming call must finish inside the first-content timeout, but official Claude can
        // legitimately think for many minutes. Streaming lets its summaries count as progress.
        private static Task<ChatResponse> GetFinalAnswerResponseAsync(
            IChatClient client,
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
            CopilotAgentRequest request,
            CancellationToken cancellationToken)
        {
            var options = BuildFinalAnswerOptions(request);
            return CopilotAnthropicPromptCacheChatClient.IsOfficialEndpoint(request.Profile)
                ? client.GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken)
                : client.GetResponseAsync(messages, options, cancellationToken);
        }

        private static string ExtractFinalAnswerText(ChatResponse response)
        {
            return string.Concat((response?.Messages ?? Array.Empty<Microsoft.Extensions.AI.ChatMessage>())
                .SelectMany(message => message.Contents)
                .OfType<TextContent>()
                .Select(content => content.Text));
        }

        internal static ReasoningOptions? BuildReasoningOptions(CopilotProfileConfig profile)
        {
            return CopilotReasoningCapabilities.GetEffectiveMode(profile) switch
            {
                CopilotReasoningMode.Disabled => new ReasoningOptions { Effort = ReasoningEffort.None, Output = ReasoningOutput.None },
                CopilotReasoningMode.Enabled => new ReasoningOptions { Effort = ReasoningEffort.Medium, Output = ReasoningOutput.Full },
                CopilotReasoningMode.Low => new ReasoningOptions { Effort = ReasoningEffort.Low, Output = ReasoningOutput.Full },
                CopilotReasoningMode.Medium => new ReasoningOptions { Effort = ReasoningEffort.Medium, Output = ReasoningOutput.Full },
                CopilotReasoningMode.High => new ReasoningOptions { Effort = ReasoningEffort.High, Output = ReasoningOutput.Full },
                // The shared enum has no Max. The local adapter preserves this exact profile value.
                CopilotReasoningMode.Max when profile.IsLocalCodex => null,
                CopilotReasoningMode.XHigh or CopilotReasoningMode.Max => new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh, Output = ReasoningOutput.Full },
                _ when CopilotReasoningCapabilities.RequestsClaudeThinkingSummaryByDefault(profile) => new ReasoningOptions { Output = ReasoningOutput.Full },
                _ => null,
            };
        }

        private static void ApplyCodexResponseOptions(
            CopilotAgentRequest request,
            ChatOptions options)
        {
            if (request.Profile.IsLocalCodex)
            {
                var effort = request.CodexReasoningEffort;
                if (effort != CopilotCodexReasoningEffort.Unspecified)
                {
                    options.AdditionalProperties ??= new();
                    options.AdditionalProperties[CopilotCodexChatClient.ReasoningEffortOverrideKey] =
                        CopilotCodexReasoningEffortSelection.GetConfigToken(effort);
                }
                return;
            }

            if (!CopilotOpenAiRequestPolicy.UsesResponsesApi(request.Profile))
                return;

            if (!CopilotOpenAiRequestPolicy.UsesOfficialOpenAiApi(request.Profile))
            {
                // The shared abstraction stops at ExtraHigh (xhigh), while profiles
                // such as DeepSeek explicitly support max. Do not send OpenAI-only
                // account identifiers or Codex overrides to compatible services.
                if (CopilotReasoningCapabilities.GetEffectiveMode(request.Profile) == CopilotReasoningMode.Max)
                {
                    options.Reasoning = null;
                    options.RawRepresentationFactory = _ => new CreateResponseOptions
                    {
                        ReasoningOptions = new ResponseReasoningOptions { ReasoningEffortLevel = new ResponseReasoningEffortLevel("max") },
                    };
                }
                return;
            }

            var hasEffortOverride = request.CodexReasoningEffort !=
                CopilotCodexReasoningEffort.Unspecified;
            var hasSummaryOverride = request.CodexReasoningSummary !=
                CopilotCodexReasoningSummary.Unspecified;
            var hasReasoningSupportOverride = request.CodexModelSupportsReasoningSummaries.HasValue;
            var hasProfileRawEffort = CopilotReasoningCapabilities.GetEffectiveMode(request.Profile)
                == CopilotReasoningMode.Max;
            var serviceTier = request.CodexFastModeEnabled
                ? CopilotCodexServiceTierSelection.GetRequestToken(request.CodexServiceTier)
                : string.Empty;
            var hasVerbosityOverride = request.CodexModelVerbosity !=
                CopilotCodexModelVerbosity.Unspecified;
            var safetyIdentifier = CopilotOpenAiSafetyIdentifier.GetCurrent();
            if (!hasEffortOverride
                    && !hasSummaryOverride
                    && !hasReasoningSupportOverride
                    && !hasProfileRawEffort
                    && serviceTier.Length == 0
                    && !hasVerbosityOverride
                    && safetyIdentifier.Length == 0)
            {
                return;
            }

            if (hasEffortOverride || hasSummaryOverride || hasReasoningSupportOverride || hasProfileRawEffort)
                options.Reasoning = null;
            options.RawRepresentationFactory = _ => BuildCodexResponseOptions(
                request,
                serviceTier,
                safetyIdentifier);
        }

        private static CreateResponseOptions BuildCodexResponseOptions(
            CopilotAgentRequest request,
            string serviceTier,
            string safetyIdentifier)
        {
            var responseOptions = new CreateResponseOptions
            {
                ReasoningOptions = BuildCodexResponseReasoningOptions(request),
            };
            if (safetyIdentifier.Length > 0)
                responseOptions.Patch.Set("$.safety_identifier"u8, safetyIdentifier);
            if (serviceTier.Length > 0)
                responseOptions.ServiceTier = new ResponseServiceTier(serviceTier);
            if (request.CodexModelVerbosity != CopilotCodexModelVerbosity.Unspecified)
            {
                responseOptions.TextOptions = new ResponseTextOptions();
                responseOptions.TextOptions.Patch.Set(
                    "$.verbosity"u8,
                    CopilotCodexModelVerbositySelection.GetConfigToken(
                        request.CodexModelVerbosity));
            }
            return responseOptions;
        }

        private static ResponseReasoningOptions? BuildCodexResponseReasoningOptions(
            CopilotAgentRequest request)
        {
            ResponseReasoningEffortLevel? effort = GetConfiguredCodexReasoningEffort(request) switch
            {
                CopilotCodexReasoningEffort.None => new ResponseReasoningEffortLevel("none"),
                CopilotCodexReasoningEffort.Minimal => ResponseReasoningEffortLevel.Minimal,
                CopilotCodexReasoningEffort.Low => ResponseReasoningEffortLevel.Low,
                CopilotCodexReasoningEffort.Medium => ResponseReasoningEffortLevel.Medium,
                CopilotCodexReasoningEffort.High => ResponseReasoningEffortLevel.High,
                CopilotCodexReasoningEffort.XHigh => new ResponseReasoningEffortLevel("xhigh"),
                CopilotCodexReasoningEffort.Max => new ResponseReasoningEffortLevel("max"),
                CopilotCodexReasoningEffort.Ultra => new ResponseReasoningEffortLevel("ultra"),
                _ => (ResponseReasoningEffortLevel?)null,
            };
            if (!effort.HasValue
                && CopilotReasoningCapabilities.GetEffectiveMode(request.Profile) == CopilotReasoningMode.Max)
            {
                effort = new ResponseReasoningEffortLevel("max");
            }

            var effectiveSummary = CopilotCodexReasoningSummarySupportSelection.ResolveSummary(
                request.CodexModelSupportsReasoningSummaries,
                request.CodexReasoningSummary);
            ResponseReasoningSummaryVerbosity? summary = request.CodexModelSupportsReasoningSummaries == false
                ? null
                : effectiveSummary switch
            {
                CopilotCodexReasoningSummary.Auto => ResponseReasoningSummaryVerbosity.Auto,
                CopilotCodexReasoningSummary.Concise => ResponseReasoningSummaryVerbosity.Concise,
                CopilotCodexReasoningSummary.Detailed => ResponseReasoningSummaryVerbosity.Detailed,
                _ => (ResponseReasoningSummaryVerbosity?)null,
            };
            return effort.HasValue || summary.HasValue
                ? new ResponseReasoningOptions
                {
                    ReasoningEffortLevel = effort,
                    ReasoningSummaryVerbosity = summary,
                }
                : null;
        }

        private static CopilotCodexReasoningEffort GetConfiguredCodexReasoningEffort(CopilotAgentRequest request)
        {
            var effort = request.CodexReasoningEffort;
            if (CopilotOpenAiRequestPolicy.HasMandatoryReasoning(request.Profile))
            {
                return effort switch
                {
                    CopilotCodexReasoningEffort.None or CopilotCodexReasoningEffort.Minimal => CopilotCodexReasoningEffort.Low,
                    CopilotCodexReasoningEffort.Ultra => CopilotCodexReasoningEffort.Max,
                    _ => effort,
                };
            }
            return effort;
        }

        private static Microsoft.Extensions.AI.ChatMessage ToFrameworkMessage(CopilotRequestMessage message)
        {
            var role = message.Role?.Trim().ToLowerInvariant() switch
            {
                "assistant" => ChatRole.Assistant,
                _ => ChatRole.User,
            };
            return new Microsoft.Extensions.AI.ChatMessage(role, message.Content ?? string.Empty);
        }

        private static CopilotTokenUsage ToCopilotUsage(UsageDetails details)
        {
            static int ToInt(long? value) => value.HasValue ? (int)Math.Clamp(value.Value, 0, int.MaxValue) : 0;

            return new CopilotTokenUsage(
                ToInt(details.InputTokenCount),
                ToInt(details.OutputTokenCount),
                ToInt(details.TotalTokenCount),
                details.CachedInputTokenCount.HasValue
                    ? ToInt(details.CachedInputTokenCount)
                    : null);
        }

        internal static Action<CopilotAgentEvent> CreateEventEmitter(Action<CopilotAgentEvent> onEvent)
        {
            ArgumentNullException.ThrowIfNull(onEvent);
            var syncRoot = new object();
            return agentEvent =>
            {
                CopilotAgentEventProtocol.Validate(agentEvent);
                lock (syncRoot)
                    onEvent(agentEvent);
            };
        }

        internal static bool ShouldResetAnswerBeforeEvent(CopilotAgentEventType eventType, int answerLength)
        {
            return answerLength > 0
                && eventType is CopilotAgentEventType.ToolStarted
                    or CopilotAgentEventType.ToolProgress
                    or CopilotAgentEventType.ToolResult
                    or CopilotAgentEventType.UserQuestionRequested;
        }

        internal static bool IsLengthLimitedOutput(AIChatFinishReason? finishReason)
        {
            return ClassifyOutputFinishReason(finishReason) == CopilotChatFinishKind.LengthLimit;
        }

        internal static bool IsContentFilteredOutput(AIChatFinishReason? finishReason)
        {
            return ClassifyOutputFinishReason(finishReason) == CopilotChatFinishKind.ContentFiltered;
        }

        internal static bool IsUnexpectedIncompleteOutput(AIChatFinishReason? finishReason)
        {
            return ClassifyOutputFinishReason(finishReason) is CopilotChatFinishKind.ToolRequested
                or CopilotChatFinishKind.Other;
        }

        private static CopilotChatFinishKind ClassifyOutputFinishReason(AIChatFinishReason? finishReason)
        {
            return finishReason.HasValue
                ? CopilotProviderFinishReasonClassifier.Classify(finishReason.Value.Value)
                : CopilotChatFinishKind.Unspecified;
        }
    }
}
