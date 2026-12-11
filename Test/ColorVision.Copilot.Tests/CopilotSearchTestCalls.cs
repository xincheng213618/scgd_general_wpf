namespace ColorVision.Copilot.Tests;

internal static class CopilotSearchTestCalls
{
    internal static CopilotFileSearchResult SearchFiles(
        IEnumerable<string> roots, string? query, string? fallbackText, bool allowPlainSearchTerms, CancellationToken cancellationToken) =>
        CopilotSearchFilesCapability.SearchWithinScope(roots, roots, query, fallbackText, allowPlainSearchTerms, cursor: null, cancellationToken);

    internal static CopilotTextSearchResult SearchText(
        IEnumerable<string> roots, string? query, string? fallbackText, CancellationToken cancellationToken) =>
        CopilotGrepTextCapability.SearchWithinScope(roots, roots, query, fallbackText, cursor: null, new CopilotTextSearchOptions(), cancellationToken);
}
