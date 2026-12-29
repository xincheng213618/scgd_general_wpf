using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;

namespace ColorVision.UI.Tests;

public sealed class FlowPickerCatalogTests
{
    [Fact]
    public void GroupUsesStepOrderAndSearchIncludesAliasesWithoutDuplicatingTemplates() => StaTest.Run(() =>
    {
        var horizontal = new TemplateModel<FlowParam>("MTF_H_MJ", new() { Id = 81 });
        var other = new TemplateModel<FlowParam>("MTF_H_JX", new() { Id = 20 });
        var white = new TemplateModel<FlowParam>("White51_MJ", new() { Id = 37 });
        var catalog = new FlowPickerCatalog([other, horizontal, white],
        [
            new("Other", false, [("Optics", "White51_MJ")]),
            new("MJ", true, [("FOV", "white51_mj"), ("Missing", "deleted"), ("Detail", "MTF_H_MJ"), ("W51", "White51_MJ")])
        ]);

        Assert.Equal("MJ", catalog.GroupName);
        Assert.Equal([white, horizontal], catalog.Group.Select(row => row.Template));
        Assert.Equal([1, 3], catalog.Group.Select(row => row.Step));
        Assert.Same(white, Assert.Single(catalog.Search("FOV mj")).Template);
        Assert.Same(white, Assert.Single(catalog.Search("Optics")).Template);
        Assert.Same(white, Assert.Single(catalog.Search("W51")).Template);
        Assert.Same(horizontal, Assert.Single(catalog.Search("#81")).Template);
        Assert.Equal([horizontal, other], catalog.Search("mtf h").Select(row => row.Template));
    });

    [Fact]
    public void RecentSelectionFollowsTheFlowAfterReorderAndIgnoresRemovedTemplates() => StaTest.Run(() =>
    {
        var a = new TemplateModel<FlowParam>("A", new() { Id = 1, FlowKey = "flow:a" });
        var b = new TemplateModel<FlowParam>("B", new() { Id = 2, FlowKey = "flow:b" });
        var history = new FlowPickerCatalog([a, b], []).All.Select(row => row.HistoryKey).ToArray();
        a.Value.Id = 2;
        a.Key = "Renamed";
        var replacement = new TemplateModel<FlowParam>("B", new() { Id = 1, FlowKey = "flow:c" });
        var catalog = new FlowPickerCatalog([replacement, a], []);

        Assert.Empty(catalog.Group);
        Assert.Same(a, Assert.Single(catalog.Recent(history)).Template);
        Assert.Same(replacement, Assert.Single(catalog.Search("B")).Template);
    });
}
