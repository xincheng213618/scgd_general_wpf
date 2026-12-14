using System.Buffers;
using System.Windows.Input;

namespace ColorVision.UI.Search;

/// <summary>Deterministic, side-effect-free ranking shared by static and provider-produced results.</summary>
public static class SearchQuery
{
    private static readonly SearchValues<char> NameSeparators = SearchValues.Create(" _-.\t\u3000");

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
        string? shortcut = ParseShortcut(normalizedQuery);
        if (shortcut != null) terms = [shortcut];
        var candidates = staticItems.Select(item => (Item: item, ProviderMatched: false))
            .Concat(dynamicItems.Select(item => (Item: item, ProviderMatched: true)))
            .Where(entry => string.IsNullOrEmpty(category) || string.Equals(entry.Item.CategoryKey, category, StringComparison.OrdinalIgnoreCase))
            .Select((entry, index) => (entry.Item, Index: index, Score: Score(entry.Item, terms, normalizedQuery, shortcut != null, entry.ProviderMatched, recentIds)))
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

    private static int Score(SearchResultItem item, string[] terms, string? normalizedQuery, bool isShortcut,
        bool providerMatched, IReadOnlyList<string>? recentIds)
    {
        int score = 0;
        foreach (string term in terms)
        {
            int termScore = ScoreTerm(item, term, isShortcut);
            if (termScore == 0 && !providerMatched) return -1;
            score += termScore;
        }
        if (normalizedQuery != null)
        {
            if (string.Equals(item.Title, normalizedQuery, StringComparison.OrdinalIgnoreCase)) score += 2000;
            else if (terms.Length > 1) score += Match(item.Title, normalizedQuery, 500, 350, 250, name: true);
        }
        if (recentIds != null)
        {
            for (int i = 0; i < Math.Min(10, recentIds.Count); i++)
            {
                if (!string.Equals(recentIds[i], item.StableId, StringComparison.OrdinalIgnoreCase)) continue;
                score += 50 - i;
                break;
            }
        }
        if (terms.Length == 0 && score == 0) return SearchHome.Priority(item);
        return score;
    }

    private static int ScoreTerm(SearchResultItem item, string term, bool isShortcut)
    {
        if (isShortcut && HasBinding(item.ShortcutText, term)) return 2000;

        // Any hit in a higher-weight field beats every hit in the lower-weight fields.
        int score = Match(item.Title, term, 1000, 800, 600, name: true);
        if (score > 0) return score;

        for (int i = 0; i < item.Aliases.Count; i++)
            score = Math.Max(score, Match(item.Aliases[i], term, 500, 450, 400, name: true));
        if (score > 0) return score;

        score = Match(item.Description, term, 250, 225, 200);
        if (score > 0) return score;

        score = Match(item.Category, term, 150, 140, 130);
        if (!isShortcut) score = Math.Max(score, Match(item.ShortcutText, term, 150, 140, 130));
        return score > 0 ? score : Match(item.GuidId, term, 100, 90, 80);
    }

    private static int Match(string value, string term, int exact, int prefix, int contains, bool name = false)
    {
        int length = term.Length;
        int index = name ? IndexOfName(value, term, out length) : value.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (index == 0)
            return value.Length == length ? exact : prefix;
        return index > 0 ? contains : 0;
    }

    // Return offsets in the original text so highlighting and ranking agree without allocating folded copies.
    internal static int IndexOfName(ReadOnlySpan<char> value, ReadOnlySpan<char> term, out int length)
    {
        length = term.Length;
        if (term.IsEmpty) return -1;
        int literal = value.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (literal >= 0 || term.Length < 2 || !char.IsLetterOrDigit(term[0]) || !char.IsLetterOrDigit(term[^1])
            || (!value.ContainsAny(NameSeparators) && !term.ContainsAny(NameSeparators))) return literal;

        char first = char.ToUpperInvariant(term[0]);
        for (int start = 0; start < value.Length; start++)
        {
            if (char.ToUpperInvariant(value[start]) != first) continue;
            int end = start + 1;
            int i = 1;
            while (end < value.Length && i < term.Length)
            {
                if (IsSeparator(value, end)) { end++; continue; }
                if (IsSeparator(term, i)) { i++; continue; }
                if (char.ToUpperInvariant(value[end]) != char.ToUpperInvariant(term[i])) break;
                end++;
                i++;
            }
            if (i == term.Length)
            {
                length = end - start;
                return start;
            }
        }
        return -1;
    }

    // Keep decimal points and dotted versions distinct, e.g. V2.0 versus V20.
    private static bool IsSeparator(ReadOnlySpan<char> text, int index)
        => NameSeparators.Contains(text[index]) && !(text[index] == '.' && char.IsDigit(text[index - 1])
            && index + 1 < text.Length && char.IsDigit(text[index + 1]));

    private static string? ParseShortcut(string? query)
    {
        if (query == null || !query.AsSpan().ContainsAny('+', ' ')) return null;
        string[] parts = query.Split(['+', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        for (int i = 0; i < parts.Length - 1; i++)
            if (parts[i].ToUpperInvariant() is not ("CTRL" or "SHIFT" or "ALT" or "WIN")) return null;

        string key = parts[^1];
        return (key.Length == 1 && char.IsAscii(key[0])) || Enum.TryParse<Key>(key, true, out _) || key.Equals("Esc", StringComparison.OrdinalIgnoreCase)
            ? string.Join("+", parts) : null;
    }

    // The separator between bindings includes spaces. A slash alone can be a key (Ctrl+/).
    private static bool HasBinding(ReadOnlySpan<char> bindings, string shortcut)
    {
        int separator;
        while ((separator = bindings.IndexOf(" / ", StringComparison.Ordinal)) >= 0)
        {
            if (bindings[..separator].Equals(shortcut, StringComparison.OrdinalIgnoreCase)) return true;
            bindings = bindings[(separator + 3)..];
        }
        return bindings.Equals(shortcut, StringComparison.OrdinalIgnoreCase);
    }
}
