using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;

namespace ColorVision.Copilot
{
    internal sealed partial class CopilotTokenBudgetChatClient : DelegatingChatClient
    {
        private const string SettledFailureUsageDataKey = "ColorVision.Copilot.SettledFailureUsage";

        internal static void PreserveSettledFailureUsage(Exception exception, CopilotTokenUsage usage)
        {
            if (usage.HasAny)
                exception.Data[SettledFailureUsageDataKey] = usage;
        }

        internal static CopilotTokenUsage ExtractResponseUsage(ChatResponse response)
        {
            ArgumentNullException.ThrowIfNull(response);
            var usage = ExtractUsage(response.Messages.SelectMany(message => message.Contents));
            return response.Usage is { } details
                ? usage.MergeProgress(ToTokenUsage(details))
                : usage;
        }

        internal static CopilotTokenUsage ExtractUsage(IEnumerable<AIContent>? contents)
        {
            var usage = CopilotTokenUsage.Empty;
            foreach (var usageContent in contents?.OfType<UsageContent>() ?? Enumerable.Empty<UsageContent>())
                usage = usage.MergeProgress(ToTokenUsage(usageContent.Details));

            return usage;
        }

        internal static CopilotTokenUsage ExtractPayloadFailureUsage(Exception exception)
        {
            var usage = CopilotTokenUsage.Empty;
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is CopilotProviderPayloadException payloadFailure)
                    usage = usage.MergeProgress(payloadFailure.ReportedUsage);
                if (current.Data[SettledFailureUsageDataKey] is CopilotTokenUsage settledUsage)
                    usage = usage.MergeProgress(settledUsage);
            }
            return usage;
        }

        private static CopilotTokenUsage ToTokenUsage(UsageDetails details)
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

        private static int AddClamped(int left, int right)
        {
            return (int)Math.Clamp((long)Math.Max(0, left) + Math.Max(0, right), 0, int.MaxValue);
        }

        private static long AddClamped(long left, long right)
        {
            var normalizedLeft = Math.Max(0, left);
            var normalizedRight = Math.Max(0, right);
            return normalizedLeft > long.MaxValue - normalizedRight
                ? long.MaxValue
                : normalizedLeft + normalizedRight;
        }

        private static long ToMilliseconds(TimeSpan delay)
        {
            return delay <= TimeSpan.Zero
                ? 0
                : (long)Math.Ceiling(delay.TotalMilliseconds);
        }

        private static long ToMilliseconds(long stopwatchTicks)
        {
            return stopwatchTicks <= 0
                ? 0
                : (long)Math.Ceiling(stopwatchTicks * 1000d / Stopwatch.Frequency);
        }

        private static int EstimateTokens(
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options,
            long responseWeight)
        {
            var weight = EstimateInputWeight(messages, options) + Math.Max(0, responseWeight);
            return WeightToTokenEstimate(weight);
        }

        private static int EstimateInputTokens(
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options)
        {
            return WeightToTokenEstimate(EstimateInputWeight(messages, options));
        }

        internal static int EstimateMessageTokens(Microsoft.Extensions.AI.ChatMessage[] messages)
        {
            return WeightToTokenEstimate(EstimateMessageWeight(messages));
        }

        private static long EstimateInputWeight(
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options)
        {
            var weight = EstimateTextWeight(options?.Instructions);
            var developerPrefix = CopilotStatelessResponsesHistoryChatClient.GetDeveloperInstructionPrefix(options);
            if (!string.IsNullOrWhiteSpace(developerPrefix))
                weight += 16 + EstimateTextWeight(developerPrefix);
            weight += EstimateToolsWeight(options?.Tools);
            weight += EstimateMessageWeight(messages);
            return weight;
        }

        private static long EstimateMessageWeight(IEnumerable<Microsoft.Extensions.AI.ChatMessage>? messages)
        {
            long weight = 0;
            foreach (var message in messages ?? Enumerable.Empty<Microsoft.Extensions.AI.ChatMessage>())
            {
                weight += 16;
                weight += EstimateContentWeight(message.Contents);
            }
            return weight;
        }

        private static long EstimateContentWeight(IEnumerable<AIContent>? contents)
        {
            long weight = 0;
            foreach (var content in contents ?? Enumerable.Empty<AIContent>())
                weight += EstimateContentWeight(content);
            return weight;
        }

        private static long EstimateContentWeight(AIContent? content)
        {
            return content switch
            {
                null => 0,
                TextContent text => EstimateTextWeight(text.Text),
                TextReasoningContent reasoning => EstimateTextWeight(reasoning.Text) + EstimateTextWeight(reasoning.ProtectedData),
                FunctionCallContent functionCall => EstimateTextWeight(functionCall.CallId)
                    + EstimateTextWeight(functionCall.Name)
                    + EstimateValueWeight(functionCall.Arguments)
                    + EstimateTextWeight(functionCall.Exception?.Message),
                FunctionResultContent functionResult => EstimateTextWeight(functionResult.CallId)
                    + EstimateValueWeight(functionResult.Result)
                    + EstimateTextWeight(functionResult.Exception?.Message),
                ToolApprovalRequestContent approvalRequest => EstimateTextWeight(approvalRequest.RequestId)
                    + EstimateContentWeight(approvalRequest.ToolCall),
                ToolApprovalResponseContent approvalResponse => EstimateTextWeight(approvalResponse.RequestId)
                    + EstimateTextWeight(approvalResponse.Reason)
                    + EstimateContentWeight(approvalResponse.ToolCall),
                ErrorContent error => EstimateTextWeight(error.Message)
                    + EstimateTextWeight(error.ErrorCode)
                    + EstimateTextWeight(error.Details),
                DataContent data => EstimateDataContentWeight(data),
                UriContent uri => EstimateTextWeight(uri.Uri?.OriginalString) + EstimateTextWeight(uri.MediaType),
                _ => EstimateTextWeight(content.ToString()),
            };
        }

        private static long EstimateToolsWeight(IEnumerable<AITool>? tools)
        {
            long weight = 0;
            foreach (var tool in tools ?? Enumerable.Empty<AITool>())
            {
                weight += EstimateTextWeight(tool.Name);
                weight += EstimateTextWeight(tool.Description);
                if (tool is AIFunction function)
                {
                    weight += function.JsonSchema.ValueKind == JsonValueKind.Undefined
                        ? 0
                        : EstimateTextWeight(function.JsonSchema.GetRawText());
                    if (function.ReturnJsonSchema is JsonElement returnSchema
                        && returnSchema.ValueKind != JsonValueKind.Undefined)
                    {
                        weight += EstimateTextWeight(returnSchema.GetRawText());
                    }
                }
            }
            return weight;
        }

        private static long EstimateValueWeight(object? value)
        {
            if (value == null)
                return 4;
            if (value is string text)
                return EstimateTextWeight(text);
            if (value is JsonElement element)
                return EstimateTextWeight(element.GetRawText());

            try
            {
                return EstimateTextWeight(JsonSerializer.Serialize(value, value.GetType()));
            }
            catch (Exception ex) when (ex is NotSupportedException or JsonException)
            {
                return EstimateTextWeight(value.ToString());
            }
        }

        private static long EstimateDataContentWeight(DataContent data)
        {
            var encodedWeight = EstimateEncodedDataWeight(data.Data.Length);
            if (encodedWeight == 0)
                encodedWeight = EstimateTextWeight(data.Uri);
            return encodedWeight + EstimateTextWeight(data.MediaType) + EstimateTextWeight(data.Name);
        }

        private static long EstimateEncodedDataWeight(int byteCount)
        {
            return byteCount <= 0 ? 0 : ((long)byteCount + 2) / 3 * 4;
        }

        private static long EstimateTextWeight(string? value)
            => CopilotTokenEstimator.EstimateTextWeight(value);

        private static int WeightToTokenEstimate(long weight)
            => CopilotTokenEstimator.WeightToTokenEstimate(weight);
    }
}
