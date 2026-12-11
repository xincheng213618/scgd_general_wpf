using ColorVision.Copilot.Mcp;
using System.Collections;
using System.Reflection;

namespace ColorVision.Copilot.Tests;

internal static class CopilotSharedStateFixture
{
    private const BindingFlags InstanceState = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags StaticState = BindingFlags.Static | BindingFlags.NonPublic;

    internal static void ResetConfirmations(CopilotMcpConfirmationStore store)
    {
        Type type = typeof(CopilotMcpConfirmationStore);
        object sync = type.GetField("_syncRoot", InstanceState)!.GetValue(store)!;
        var actions = (List<ConfirmableAction>)type.GetField("_actions", InstanceState)!.GetValue(store)!;
        lock (sync)
        {
            foreach (ConfirmableAction action in actions)
                action.ClearReviewDetails();
            actions.Clear();
            store.ActionLifetime = (TimeSpan)type.GetField("DefaultLifetime", StaticState)!.GetValue(null)!;
        }

        type.GetMethod("RaiseActionsChanged", InstanceState)!.Invoke(store, null);
    }

    internal static void ResetAuditLog(Type logger)
    {
        object sync = logger.GetField("SyncRoot", StaticState)!.GetValue(null)!;
        var entries = (IList)logger.GetField("RecentEntries", StaticState)!.GetValue(null)!;
        lock (sync)
            entries.Clear();

        if (logger == typeof(CopilotMcpAuditLogger))
        {
            object scope = logger.GetField("CurrentScope", StaticState)!.GetValue(null)!;
            scope.GetType().GetProperty(nameof(AsyncLocal<object>.Value))!.SetValue(scope, null);
        }
    }
}
