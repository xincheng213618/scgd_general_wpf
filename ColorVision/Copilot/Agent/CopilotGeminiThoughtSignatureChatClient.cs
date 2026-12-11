#pragma warning disable SCME0001
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using System;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace ColorVision.Copilot
{
    // Gemini's OpenAI compatibility API requires its opaque signature back on the original
    // tool call. The typed SDK retains it as extension JSON, but MEAI's portable call drops it.
    internal sealed class CopilotGeminiThoughtSignatureChatClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        private const string SignatureKey = "ColorVision.Gemini.ThoughtSignature";
        private static ReadOnlySpan<byte> SignaturePath => "$.extra_content.google.thought_signature"u8;

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(PrepareMessages(messages), options, cancellationToken).ConfigureAwait(false);
            if (response.RawRepresentation is ChatCompletion completion && completion.ToolCalls.Count > 0)
            {
                var signatures = CollectSignatures(completion.ToolCalls.Select(call => ((string?)call.Id, ReadSignature(call.Patch))));
                foreach (var message in response.Messages)
                    PreserveSignatures(message.Contents, signatures);
            }
            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var streamedCalls = new Dictionary<int, (string? Id, string? Signature)>();
            await foreach (var update in base.GetStreamingResponseAsync(PrepareMessages(messages), options, cancellationToken).ConfigureAwait(false))
            {
                if (update.RawRepresentation is StreamingChatCompletionUpdate completion)
                {
                    foreach (var toolCall in completion.ToolCallUpdates)
                    {
                        streamedCalls.TryGetValue(toolCall.Index, out var previous);
                        var id = string.IsNullOrEmpty(toolCall.ToolCallId) ? null : toolCall.ToolCallId;
                        var signature = ReadSignature(toolCall.Patch);
                        if ((id != null && previous.Id != null && id != previous.Id)
                            || (signature != null && previous.Signature != null && signature != previous.Signature))
                            throw new InvalidDataException("Gemini changed a tool call ID or thought signature within the same stream.");
                        streamedCalls[toolCall.Index] = (id ?? previous.Id, signature ?? previous.Signature);
                    }
                }
                if (streamedCalls.Count != 0 && update.Contents.Any(content => content is FunctionCallContent))
                {
                    PreserveSignatures(update.Contents, CollectSignatures(streamedCalls.Values));
                }
                yield return update;
            }
        }

        private static string? ReadSignature(JsonPatch patch) =>
            patch.TryGetValue(SignaturePath, out string? signature) && !string.IsNullOrEmpty(signature) ? signature : null;

        private static Dictionary<string, string> CollectSignatures(IEnumerable<(string? Id, string? Signature)> calls)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var signatures = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (id, signature) in calls)
            {
                if (string.IsNullOrEmpty(id))
                    continue;
                if (!seen.Add(id))
                    throw new InvalidDataException("Gemini returned duplicate tool call IDs.");
                if (signature != null)
                    signatures.Add(id, signature);
            }
            return signatures;
        }

        private static void PreserveSignatures(IEnumerable<AIContent> contents, IReadOnlyDictionary<string, string> signatures)
        {
            foreach (var call in contents.OfType<FunctionCallContent>())
            {
                if (!signatures.TryGetValue(call.CallId, out var signature))
                    continue;

                call.AdditionalProperties ??= new();
                call.AdditionalProperties[SignatureKey] = signature;
            }
        }

        private static IEnumerable<ChatMessage> PrepareMessages(IEnumerable<ChatMessage> messages)
        {
            foreach (var message in messages)
            {
                if (message.Role != ChatRole.Assistant || !message.Contents.OfType<FunctionCallContent>().Any(call => GetSignature(call) != null))
                {
                    yield return message;
                    continue;
                }

                var toolCalls = message.Contents.OfType<FunctionCallContent>().Select(ToNativeToolCall).ToArray();
                var text = message.Contents.OfType<TextContent>().Select(content => ChatMessageContentPart.CreateTextPart(content.Text)).ToArray();
                var native = text.Length > 0 ? new AssistantChatMessage(text) : new AssistantChatMessage(toolCalls);
                if (text.Length > 0)
                {
                    foreach (var toolCall in toolCalls)
                        native.ToolCalls.Add(toolCall);
                }

                var prepared = message.Clone();
                prepared.RawRepresentation = native;
                yield return prepared;
            }
        }

        private static string? GetSignature(FunctionCallContent call)
        {
            if (call.AdditionalProperties?.TryGetValue(SignatureKey, out var value) != true)
                return null;
            return value switch
            {
                string signature => signature,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => null,
            };
        }

        private static ChatToolCall ToNativeToolCall(FunctionCallContent call)
        {
            var arguments = JsonSerializer.SerializeToUtf8Bytes(call.Arguments, AIJsonUtilities.DefaultOptions);
            var native = ChatToolCall.CreateFunctionToolCall(call.CallId, call.Name, new BinaryData(arguments));
            var signature = GetSignature(call);
            if (!string.IsNullOrEmpty(signature))
                native.Patch.Set(SignaturePath, signature);
            return native;
        }
    }
}
