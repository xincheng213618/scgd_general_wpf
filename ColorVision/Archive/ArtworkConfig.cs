using ColorVision.UI;
using System.Collections.Generic;
using System.ComponentModel;

namespace ColorVision.Archive;

internal sealed class ArtworkConfig : IConfig
{
    [Browsable(false)]
    public HashSet<string> Favorites { get; set => field = value ?? []; } = [];

    internal bool Toggle(string id, ConfigHandler handler)
    {
        var next = new ArtworkConfig { Favorites = [.. Favorites] };
        if (!next.Favorites.Add(id)) next.Favorites.Remove(id);
        return handler.TrySaveAndPublish(next, () => Favorites = next.Favorites, out _)
            == ConfigSavePublicationStatus.PersistedAndPublished;
    }
}
