using ColorVision.UI.Search;

namespace ColorVision.UI.Tests;

public sealed class SearchQueryMatchingTests
{
    [Fact]
    public void CompactNameSearchKeepsLiteralTitleFirstAndHighlightsTheOriginalSpan()
    {
        var exact = Template("White51Test");
        var compound = Template("White51_Test");
        var alias = Template("白场", "White51-Test");
        Assert.Equal([exact, compound, alias],
            SearchQuery.MatchAndRank([alias, compound, exact], [], "white51test", recentIds: [compound.StableId]));

        var runs = SearchHighlightTextBlock.SplitHighlights("模板 White51_Test (V2)", "white51test");
        Assert.Equal([("模板 ", false), ("White51_Test", true), (" (V2)", false)], runs);
    }

    [Fact]
    public void CompoundAliasesStillRequireEveryOtherTerm()
    {
        var camera = Template("曝光", "SV6100.Camera");
        var other = Template("对焦", "SV6100.Camera");
        Assert.Same(camera, Assert.Single(SearchQuery.MatchAndRank([other, camera], [], "sv6100-camera 曝光")));
        Assert.Empty(SearchQuery.MatchAndRank([camera], [], "sv6100camera 增益"));
    }

    [Fact]
    public void AdjacentOrderedTermsOutrankScatteredOrReversedTerms()
    {
        var phrase = Template("白场_曝光");
        var scattered = Template("白场_自动曝光");
        var reversed = Template("曝光 白场");
        var result = SearchQuery.MatchAndRank([reversed, scattered, phrase], [], "白场　曝光", recentIds: [scattered.StableId]);
        Assert.Same(phrase, result[0]);
        Assert.Equal(3, result.Count);
    }

    [Theory]
    [InlineData("V2.0", "V20")]
    [InlineData("V20", "V2.0")]
    [InlineData("White51_Test", "---")]
    [InlineData("White51_Test", "WhiteTest")]
    public void NameMatchingPreservesVersionsAndDoesNotSkipArbitraryCharacters(string name, string query)
        => Assert.Empty(SearchQuery.MatchAndRank([Template(name)], [], query));

    [Theory]
    [InlineData("Ctrl+S")]
    [InlineData("ctrl + s")]
    [InlineData("CTRL　S")]
    public void CompleteShortcutMatchesOneBindingAndNotPrefixesOrLettersFromOtherFields(string query)
    {
        var save = Command("保存", "F2 / Ctrl+S");
        var saveAs = Command("另存为", "Ctrl+Shift+S");
        var other = Command("Settings", "Ctrl+W / Ctrl+F4");
        Assert.Same(save, Assert.Single(SearchQuery.MatchAndRank([saveAs, other, save], [], query)));
    }

    [Fact]
    public void SlashKeyAndFunctionKeysAreDistinctFromTheBindingSeparatorAndLongerKeys()
    {
        var first = Command("注释", "Ctrl+/ / Ctrl+F1");
        var second = Command("帮助", "Ctrl+F12");
        Assert.Same(first, Assert.Single(SearchQuery.MatchAndRank([second, first], [], "Ctrl + /")));
        Assert.Same(first, Assert.Single(SearchQuery.MatchAndRank([second, first], [], "Ctrl F1")));
    }

    private static SearchResultItem Template(string title, params string[] aliases)
        => new(new SearchMeta { Type = SearchType.File, Header = title, Aliases = aliases }, "Templates");

    private static SearchResultItem Command(string title, string shortcut)
        => new(new SearchMeta { Header = title }, "Commands", shortcut);
}
