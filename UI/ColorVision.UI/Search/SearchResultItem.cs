using System.Text.RegularExpressions;

namespace ColorVision.UI.Search;

/// <summary>A display snapshot with the original command retained for execution on its owning UI context.</summary>
public sealed class SearchResultItem
{
    public SearchResultItem(ISearch source, string providerId, string shortcutText = "")
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        ProviderId = providerId;
        GuidId = source.GuidId ?? string.Empty;
        ISearchMetadata? metadata = source as ISearchMetadata;
        ActionId = metadata?.ActionId ?? string.Empty;
        CategoryKey = !string.IsNullOrWhiteSpace(metadata?.CategoryKey) ? metadata.CategoryKey : source.Type switch
        {
            SearchType.File => "Templates",
            SearchType.ThirdPartyApp => "Tools",
            SearchType.Link => "External",
            _ => "Commands",
        };
        Context = (source as SearchMeta)?.Context?.Trim() ?? string.Empty;
        // The menu provider has already normalized WPF headers. User-supplied template,
        // workspace and setting names may contain literal underscores.
        string header = source.Header?.Trim() ?? string.Empty;
        Title = source.Type == SearchType.Menu && CategoryKey == "Commands" && !GuidId.StartsWith("menu:", StringComparison.Ordinal)
            ? CleanTitle(header) : header;
        Category = !string.IsNullOrWhiteSpace(metadata?.Category) ? metadata.Category : SearchPaletteText.Get("Category" + CategoryKey);
        Description = !string.IsNullOrWhiteSpace(metadata?.Description) ? metadata.Description : SearchPaletteText.Get(CategoryKey switch
        {
            "Templates" => "DescriptionTemplate",
            "Tools" => "DescriptionTool",
            "External" => "DescriptionExternalSearch",
            _ => "DescriptionCommand",
        });
        Aliases = metadata?.Aliases?.Where(alias => !string.IsNullOrWhiteSpace(alias)).ToArray() ?? [];
        ShortcutText = shortcutText;
        StableId = !string.IsNullOrWhiteSpace(ActionId) ? "action:" + ActionId
            : !string.IsNullOrWhiteSpace(GuidId) ? $"{source.Type}:{GuidId}"
            : $"{providerId}:{source.Type}:{Title}";
    }

    public ISearch Source { get; }
    internal string GuidId { get; }
    public string ProviderId { get; }
    public string StableId { get; }
    public string Title { get; }
    public string Context { get; }
    public string Description { get; }
    public string CategoryKey { get; }
    public string Category { get; }
    public IReadOnlyList<string> Aliases { get; }
    public string ActionId { get; }
    public string ShortcutText { get; }

    internal static string CleanTitle(string value)
    {
        string title = Regex.Replace(value.Trim(), @"(?:[（(][&_]?[A-Za-z0-9][）)]\s*)?(?:\.{3}|…+)$|[（(][&_][A-Za-z0-9][）)]$", string.Empty);
        return Regex.Replace(title, "__(?=.)|_(?=.)", match => match.Value.Length == 2 ? "_" : string.Empty).Trim();
    }
}

public sealed record SearchQueryResult(IReadOnlyList<SearchResultItem> Items, IReadOnlyList<string> FailedSources, bool IsTruncated)
{
    internal int RecentCount { get; init; }
}
