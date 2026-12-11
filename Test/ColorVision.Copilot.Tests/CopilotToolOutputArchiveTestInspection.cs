using System.Collections;
using System.Reflection;

namespace ColorVision.Copilot.Tests;

internal static class CopilotToolOutputArchiveTestInspection
{
    internal static IReadOnlyList<CopilotToolOutputArchiveSnapshot> GetSnapshots(
        this CopilotToolOutputArchiveRegistry registry, string? conversationId)
    {
        string normalizedId = (conversationId ?? string.Empty).Trim();
        if (normalizedId.Length == 0)
            return [];

        const BindingFlags state = BindingFlags.Instance | BindingFlags.NonPublic;
        Type type = typeof(CopilotToolOutputArchiveRegistry);
        object sync = type.GetField("_syncRoot", state)!.GetValue(registry)!;
        var entries = (IEnumerable)type.GetField("_entries", state)!.GetValue(registry)!;
        lock (sync)
        {
            return entries.Cast<object>()
                .Select(entry => (CopilotToolOutputArchiveSnapshot)entry.GetType().GetProperty("Snapshot")!.GetValue(entry)!)
                .Where(snapshot => string.Equals(snapshot.ConversationId, normalizedId, StringComparison.Ordinal))
                .OrderByDescending(snapshot => snapshot.CreatedAtUtc)
                .ToArray();
        }
    }
}
