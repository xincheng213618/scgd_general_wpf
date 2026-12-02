namespace ColorVision.UI.Search;

/// <summary>Deterministic, side-effect-free ranking shared by static and provider-produced results.</summary>
public static class SearchQuery
{
    public static IReadOnlyList<SearchResultItem> MatchAndRank(IEnumerable<SearchResultItem> staticItems,
        IEnumerable<SearchResultItem> dynamicItems, string query, int limit = 60,
        string? category = null, IReadOnlyList<string>? recentIds = null, int perSourceLimit = 20)
        => Rank(staticItems, dynamicItems, query, limit, category, recentIds, perSourceLimit, trackQuotaOverflow: false).Items;

    internal static (IReadOnlyList<SearchResultItem> Items, bool HasQuotaOverflow) Rank(
        IEnumerable<SearchResultItem> staticItems, IEnumerable<SearchResultItem> dynamicItems, string query, int limit,
        string? category, IReadOnlyList<string>? recentIds, int perSourceLimit, bool trackQuotaOverflow)
    {
        if (limit <= 0 || perSourceLimit <= 0) return ([], false);
        string[] terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? normalizedQuery = terms.Length == 0 ? null : string.Join(" ", terms);
        var candidates = staticItems.Select(item => (Item: item, ProviderMatched: false))
            .Concat(dynamicItems.Select(item => (Item: item, ProviderMatched: true)))
            .Where(entry => string.IsNullOrEmpty(category) || string.Equals(entry.Item.CategoryKey, category, StringComparison.OrdinalIgnoreCase))
            .Select((entry, index) => (entry.Item, Index: index, Score: Score(entry.Item, terms, normalizedQuery, entry.ProviderMatched, recentIds)))
            .Where(entry => entry.Score >= 0)
            .OrderBy(entry => entry.Item.CategoryKey == "External")
            .ThenByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Index);

        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var results = new List<SearchResultItem>();
        HashSet<string>? excludedByQuota = null;
        bool quotaOverflow = false;
        foreach (var entry in candidates)
        {
            int count = counts.GetValueOrDefault(entry.Item.ProviderId);
            string identity = entry.Item.StableId;
            if (count >= perSourceLimit)
            {
                if (trackQuotaOverflow && !quotaOverflow && !identities.Contains(identity))
                {
                    excludedByQuota ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    excludedByQuota.Add(identity);
                    // Even if later sources recover some of these IDs, the result cap leaves no room for them all.
                    if (excludedByQuota.Count >= limit - results.Count)
                    {
                        quotaOverflow = true;
                        excludedByQuota = null;
                    }
                }
                continue;
            }
            if (!identities.Add(identity)) continue;
            // A later result from a different source can still represent the same command.
            excludedByQuota?.Remove(identity);
            counts[entry.Item.ProviderId] = count + 1;
            results.Add(entry.Item);
            if (results.Count >= limit) return (results, false);
        }
        return (results, quotaOverflow || excludedByQuota is { Count: > 0 });
    }

    private static int Score(SearchResultItem item, string[] terms, string? normalizedQuery, bool providerMatched, IReadOnlyList<string>? recentIds)
    {
        int score = 0;
        foreach (string term in terms)
        {
            int termScore = ScoreTerm(item, term);
            if (termScore == 0 && !providerMatched) return -1;
            score += termScore;
        }
        if (normalizedQuery != null && string.Equals(item.Title, normalizedQuery, StringComparison.OrdinalIgnoreCase)) score += 2000;
        if (recentIds != null)
        {
            for (int i = 0; i < Math.Min(10, recentIds.Count); i++)
            {
                if (!string.Equals(recentIds[i], item.StableId, StringComparison.OrdinalIgnoreCase)) continue;
                score += 50 - i;
                break;
            }
        }
        if (terms.Length == 0 && !string.IsNullOrEmpty(item.ShortcutText)) score += 10;
        return score;
    }

    private static int ScoreTerm(SearchResultItem item, string term)
    {
        // Any hit in a higher-weight field beats every hit in the lower-weight fields.
        int score = Match(item.Title, term, 1000, 800, 600);
        if (score > 0) return score;

        foreach (string alias in item.Aliases)
            score = Math.Max(score, Match(alias, term, 500, 450, 400));
        if (score > 0) return score;

        score = Match(item.Description, term, 250, 225, 200);
        if (score > 0) return score;

        score = Math.Max(Match(item.Category, term, 150, 140, 130), Match(item.ShortcutText, term, 150, 140, 130));
        return score > 0 ? score : Match(item.Source.GuidId ?? string.Empty, term, 100, 90, 80);
    }

    private static int Match(string value, string term, int exact, int prefix, int contains)
    {
        int index = value.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (index == 0)
            return value.Length == term.Length ? exact : prefix;
        return index > 0 ? contains : 0;
    }
}
