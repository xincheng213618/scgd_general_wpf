using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Copilot
{
    internal sealed record CopilotCodexModel(string Id, IReadOnlySet<string>? ReasoningEfforts);

    internal static class CopilotCodexModelCatalog
    {
        internal static async Task<IReadOnlyList<CopilotCodexModel>> ReadAsync(ICopilotCodexAppServer server,
            CancellationToken token, string? modelProvider = null, bool includeHidden = false)
        {
            var models = new List<CopilotCodexModel>();
            var modelIds = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var response = await server.RequestAsync("model/list", new { limit = 100, cursor, modelProvider, includeHidden }, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (response is not JsonObject page || page["data"] is not JsonArray entries)
                {
                    if (cursor != null)
                        throw new InvalidOperationException("Codex 返回了无效的后续模型列表，请更新 Codex 后重试。");
                    break;
                }

                foreach (var entry in entries)
                {
                    if (entry is not JsonObject model || GetString(model["model"]) is not { } id || !modelIds.Add(id))
                        continue;

                    HashSet<string>? efforts = null;
                    if (model["supportedReasoningEfforts"] is JsonArray options)
                    {
                        efforts = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var option in options)
                            if (option is JsonObject effort && GetString(effort["reasoningEffort"]) is { } value)
                                efforts.Add(value);
                    }
                    models.Add(new CopilotCodexModel(id, efforts));
                }

                cursor = GetString(page["nextCursor"]);
                if (cursor != null && !cursors.Add(cursor))
                    throw new InvalidOperationException("Codex 返回了重复的模型列表游标，请更新 Codex 后重试。");
            }
            while (cursor != null);

            return models;
        }

        internal static string? GetString(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
    }
}
