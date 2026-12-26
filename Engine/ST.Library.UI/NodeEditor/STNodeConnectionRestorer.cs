using System;
using System.Collections.Generic;
using System.Linq;

namespace ST.Library.UI.NodeEditor;

internal static class STNodeConnectionRestorer
{
    public static ConnectionStatus Restore(
        IEnumerable<(STNodeOption Output, STNodeOption Input)> connections,
        bool isOwnerOfOwner)
    {
        var pending = connections.ToList();
        HashSet<STNode> missingTypeHubs = null;
        void TrackMissingType(STNodeHubOption hub)
        {
            if (hub == null) return;
            hub.RestoringMissingType = true;
            (missingTypeHubs ??= new()).Add(hub.Owner);
        }

        bool retryUntyped = false;
        while (pending.Count > 0)
        {
            var deferred = new List<(STNodeOption Output, STNodeOption Input)>();
            foreach (var connection in pending)
            {
                // Hub port types are inferred from restored connections, not saved in the node payload.
                // Restore their typed neighbours first; drawing order must not decide whether a graph loads.
                STNode outputNode = connection.Output.Owner;
                STNode inputNode = connection.Input.Owner;
                var outputHub = connection.Output as STNodeHubOption;
                var inputHub = connection.Input as STNodeHubOption;
                bool untyped = connection.Output.DataType == typeof(object) && connection.Input.DataType == typeof(object);
                bool missingType = !isOwnerOfOwner && untyped && (outputNode is STMissingNode || inputNode is STMissingNode);
                if (untyped && outputHub != null && inputHub != null)
                {
                    missingType = retryUntyped && (outputNode.HasArchivedPorts && inputNode.HasArchivedPorts
                        || missingTypeHubs?.Contains(outputNode) == true || missingTypeHubs?.Contains(inputNode) == true);
                    if (!missingType)
                    {
                        deferred.Add(connection);
                        continue;
                    }
                }

                bool outputLocked = outputNode.LockOption;
                bool inputLocked = inputNode.LockOption;
                outputNode.LockOption = false;
                inputNode.LockOption = false;
                try
                {
                    if (missingType)
                    {
                        TrackMissingType(outputHub);
                        TrackMissingType(inputHub);
                    }
                    ConnectionStatus status = connection.Output.ConnectOption(connection.Input, isOwnerOfOwner);
                    if (status != ConnectionStatus.Connected)
                        return status;
                }
                finally
                {
                    if (outputHub != null) outputHub.RestoringMissingType = false;
                    if (inputHub != null) inputHub.RestoringMissingType = false;
                    outputNode.LockOption = outputLocked;
                    inputNode.LockOption = inputLocked;
                }
            }

            // If typed neighbours are exhausted, propagate only from a missing
            // type or a pending archive. Reject an ordinary untyped component.
            if (deferred.Count == pending.Count)
            {
                if (retryUntyped || isOwnerOfOwner) return ConnectionStatus.ErrorType;
                retryUntyped = true;
            }
            pending = deferred;
        }
        return ConnectionStatus.Connected;
    }
}
