using ColorVision.Common.Utilities;
using System.Collections;
using System.Reflection;

namespace ColorVision.UI.Tests;

public sealed class TemplateKeywordFilterTests
{
    [Fact]
    public void SearchMatchesAcrossDeclaredPropertiesAndPreservesSourceOrder()
    {
        var first = new NamedTemplate { Name = "White panel", Id = 72 };
        var second = new DerivedTemplate { Name = "White panel", Id = 13 };
        var third = new NamedTemplate { Name = "Panel WHITE", Id = 722 };
        IEnumerable source = new object?[] { third, null, "white 72", second, first };

        Assert.Equal([third, first], FilterHelper.FilterByKeywords<NamedTemplate>(source, "  WhItE   72  "));
        Assert.Empty(FilterHelper.FilterByKeywords<NamedTemplate>(source, "white\t72"));
        Assert.Empty(FilterHelper.FilterByKeywords<NamedTemplate>(source, "derived-only"));
    }

    [Fact]
    public void BlankSearchRetainsTheExistingNullRulesForEachOverload()
    {
        var row = new NamedTemplate { Name = "White panel" };
        IEnumerable<NamedTemplate> source = new[] { null!, row };

        Assert.Equal(new[] { null!, row }, FilterHelper.FilterByKeywords(source, "   "));
        Assert.Equal([row], FilterHelper.FilterByKeywords<NamedTemplate>((IEnumerable)source, "   "));
        Assert.Throws<TargetException>(() => FilterHelper.FilterByKeywords(source, "white"));
    }

    [Fact]
    public void EachKeywordReadsCurrentValuesInOrder()
    {
        var item = new ChangingValue();
        var matches = FilterHelper.FilterByKeywords<ChangingValue>(new[] { item }, "alpha beta");

        Assert.Same(item, Assert.Single(matches));
        Assert.Equal(2, item.ReadCount);
    }

    [Fact]
    public void PropertyFailuresRetainTheirReflectionException()
    {
        TargetInvocationException failure = Assert.Throws<TargetInvocationException>(
            () => FilterHelper.FilterByKeywords<FaultingValue>(new[] { new FaultingValue() }, "word"));

        Assert.Equal("getter failure", Assert.IsType<InvalidOperationException>(failure.InnerException).Message);
    }

    private class NamedTemplate
    {
        public required string Name { get; init; }
        public int Id { get; init; }
    }

    private sealed class DerivedTemplate : NamedTemplate
    {
        public string AdditionalName => "derived-only";
    }

    private sealed class ChangingValue
    {
        public int ReadCount { get; private set; }
        public string Text => ++ReadCount == 1 ? "alpha" : "beta";
    }

    private sealed class FaultingValue
    {
        public string Text => throw new InvalidOperationException("getter failure");
    }
}
