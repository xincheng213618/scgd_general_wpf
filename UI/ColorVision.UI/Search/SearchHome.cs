namespace ColorVision.UI.Search;

/// <summary>Promote real navigation commands before the per-provider cap. Missing modules contribute nothing.</summary>
internal static class SearchHome
{
    private const int MaxShortcuts = 8;

    internal static int Priority(SearchResultItem item) => item.GuidId switch
    {
        SearchMenuId.Flow => 10,
        SearchMenuId.DevicePanel => 9,
        SearchMenuId.DeviceSettings => 8,
        SearchMenuId.Poi => 7,
        SearchMenuId.OpenFile => 6,
        SearchMenuId.OpenWorkspace => 5,
        SearchMenuId.Log => 4,
        SearchMenuId.Settings => 3,
        SearchMenuId.OpenFolder => 2,
        SearchMenuId.Plugins => 1,
        _ => 0
    };

    internal static IReadOnlyList<SearchPaletteEntry> CreateEntries(SearchQueryResult response, Func<SearchResultItem, bool> canExecute)
    {
        var results = new List<SearchPaletteEntry>();
        foreach (SearchResultItem item in response.Items.Take(response.RecentCount))
        {
            if (canExecute(item)) results.Add(new(item, true, results.Count == 0 ? SearchPaletteText.Get("Recent") : null));
        }

        int recent = results.Count;
        foreach (SearchResultItem item in response.Items.Skip(response.RecentCount).Where(item => Priority(item) > 0))
        {
            if (canExecute(item)) results.Add(new(item, true, results.Count == recent ? SearchPaletteText.Get("QuickAccess") : null));
            if (results.Count - recent == MaxShortcuts) break;
        }
        // Standalone hosts or installations with menu indexing disabled can still browse their own catalog.
        if (results.Count == 0)
        {
            foreach (SearchResultItem item in response.Items.Where(canExecute).Take(MaxShortcuts))
                results.Add(new(item, true, results.Count == 0 ? SearchPaletteText.Get("Browse") : null));
        }
        return results;
    }
}
