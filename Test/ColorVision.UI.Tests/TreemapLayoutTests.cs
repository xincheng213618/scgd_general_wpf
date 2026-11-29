using ColorVision.UI.Desktop.ThirdPartyApps.Treemap;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class TreemapLayoutTests
{
    [Fact]
    public void LayoutKeepsChildrenAboveTheirParentInRenderOrderAcrossSuccessiveRows()
    {
        var root = new TreemapNode();
        var folder = new TreemapNode { Name = "folder" };
        var first = new TreemapNode { Name = "first", Size = 3 };
        var second = new TreemapNode { Name = "second", Size = 3 };
        var sibling = new TreemapNode { Name = "sibling", Size = 4 };
        folder.AddChild(first);
        folder.AddChild(second);
        root.AddChild(sibling);
        root.AddChild(folder);
        root.RecalculateSize();
        var layout = new TreemapLayout();

        layout.Calculate(root, new Rect(0, 0, 100, 100));

        Assert.Equal(new[] { folder, first, second, sibling }, layout.RenderOrder.Select(item => item.node));
        Assert.Equal(new Rect(0, 0, 60, 100), layout.LayoutResult[folder]);
        Assert.Equal(new Rect(60, 0, 40, 100), layout.LayoutResult[sibling]);
        Assert.All(new[] { first, second }, child =>
            Assert.True(new Rect(2, 15, 56, 83).Contains(layout.LayoutResult[child])));
        Assert.All(layout.RenderOrder, item => Assert.Equal(item.rect, layout.LayoutResult[item.node]));
    }
}
