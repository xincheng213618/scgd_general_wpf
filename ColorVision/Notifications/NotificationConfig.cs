using ColorVision.UI;
using System.Collections.Generic;
using System.ComponentModel;

namespace ColorVision.Notifications;

internal readonly record struct NotificationKey(string Subject, string Revision);

internal sealed class NotificationConfig : IConfig
{
    // Keep only the last explicit choice per subject, even across directory reloads.
    [Browsable(false)]
    public Dictionary<string, string> MutedRevisions { get; set => field = value ?? []; } = [];

    internal bool IsMuted(NotificationKey key) =>
        MutedRevisions.TryGetValue(key.Subject, out var revision) && revision == key.Revision;

    internal bool TryMute(NotificationKey key, ConfigHandler handler)
    {
        var next = new NotificationConfig { MutedRevisions = new(MutedRevisions) { [key.Subject] = key.Revision } };
        return handler.TrySaveAndPublish(next, () => MutedRevisions = next.MutedRevisions, out _)
            == ConfigSavePublicationStatus.PersistedAndPublished;
    }
}
