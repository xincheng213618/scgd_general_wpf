using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SFR;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class BmwDrawingSelectionTests
{
    [Fact]
    public void ExistingRectanglesKeepIdentityAcrossSingleBatchAndMovedRuns()
    {
        var state = new BmwDrawingAnalysisState();
        var a = new Rectangle(new(10,20,40,50));
        var b = new Rectangle(new(100,200,60,70));
        var scope = new ImageSelectionScope(Guid.NewGuid(),1,2000,2000,192,192);
        var single = state.Capture([b],scope);
        var batch = state.Capture([a,b],scope);
        Assert.Equal(single[0].Id,batch[1].Id);
        Assert.NotEqual(batch[0].Id,batch[1].Id);
        Assert.Equal(200,batch[1].Roi.X);
        Assert.Equal(400,batch[1].Roi.Y);
        Assert.Equal(120,batch[1].Roi.Width);
        b.Rect = new(150,250,60,70);
        var moved = state.Capture([b],scope);
        Assert.Equal(single[0].Id,moved[0].Id);
        Assert.Equal(300,moved[0].Roi.X);
        Assert.Single(state.Capture([b,b],scope));
    }

    [Fact]
    public void OutOfImageRectangleIsNotClippedOrDropped()
    {
        var state = new BmwDrawingAnalysisState();
        var result = state.Capture([new Rectangle(new(-10,20,50,60)),new Rectangle(Rect.Empty)],new(Guid.NewGuid(),1,100,100,96,96));
        Assert.Equal(2,result.Count);
        Assert.Equal(-10,result[0].Roi.X);
        Assert.Equal(50,result[0].Roi.Width);
        Assert.Equal(0,result[1].Roi.Width);
    }

    private sealed class Rectangle(Rect rect) : IRectangle
    {
        public Rect Rect { get; set; } = rect;
    }
}
