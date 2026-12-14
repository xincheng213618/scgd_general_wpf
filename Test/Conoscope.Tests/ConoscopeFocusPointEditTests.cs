using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor.Draw;
using Conoscope.Presentation;
using System.Windows;
using Edit = Conoscope.ConoscopeView.FocusPointPolarEditModel;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeFocusPointEditTests
{
    private static readonly Point Origin = new(120, 120);

    [Fact]
    public Task RenamePreservesTheExactPositionAndBothImportedAxes() => ConoscopeTestWorkspace.Run(() =>
    {
        using var host = new ConoscopeImageHost();
        host.SetFocusCircleBoundary(Origin, 120);
        host.ReplaceFocusCirclesFromPoiPoints([new PoiPoint(1, 1, "A", PoiShape.Circle, 43.25, 76.875, 28, 18)]);
        var circle = Assert.Single(host.FocusCircles);
        circle.Attribute.Msg = "measured";
        var original = circle.Attribute.Center;
        Edit edit = new(circle, Origin, 120, 2, 60) { Name = "B" };
        edit.ApplyTo(circle);
        var saved = ConoscopeFocusToolbar.ToPoiPoint(circle);
        Assert.Equal("B", saved.Name);
        Assert.Equal(28, saved.PixWidth);
        Assert.Equal(18, saved.PixHeight);
        Assert.Equal(original, circle.Attribute.Center);
        Assert.Equal("measured", circle.Attribute.Msg);

        edit.AzimuthDegrees = -90;
        edit.ApplyTo(circle);
        Assert.Equal(270, edit.AzimuthDegrees);
        Assert.Equal(120, circle.Attribute.Center.X, 8);
        Assert.Equal(120 + edit.DistancePixels, circle.Attribute.Center.Y, 8);
        Assert.Equal(9, circle.Attribute.RadiusY);
    });

    [Fact]
    public Task MovingAndShrinkingTogetherUsesTheNewBoundaryDistance() => ConoscopeTestWorkspace.Run(() =>
    {
        using var host = new ConoscopeImageHost();
        host.SetFocusCircleBoundary(Origin, 120);
        host.ReplaceFocusCirclesFromPoiPoints([new PoiPoint(1, 1, "A", PoiShape.Circle, 130, 120, 40, 40)]);
        var circle = Assert.Single(host.FocusCircles);
        Edit edit = new(circle, Origin, 120, 2, 60) { PolarDegrees = 55, RadiusDegrees = 2.5 };
        edit.ApplyTo(circle);
        Assert.Equal(new Point(230, 120), circle.Attribute.Center);
        Assert.Equal(5, circle.Attribute.Radius);
        Assert.Equal(5, circle.Attribute.RadiusY);
    });

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public Task PixelAndDegreeValuesStayConsistentAtTheMinimumAndIgnoreNonFiniteInput(double scale) => ConoscopeTestWorkspace.Run(() =>
    {
        var circle = new DVCircleText(new CircleTextProperties { Center = new Point(150, 120), Radius = 12 });
        Edit edit = new(circle, Origin, 120, scale, 60) { RadiusDegrees = 0 };
        Assert.Equal(4, edit.RadiusPixels);
        Assert.Equal(2, edit.RadiusDegrees);
        edit.RadiusPixels = 16;
        edit.DistancePixels = 40;
        foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            edit.AzimuthDegrees = invalid;
            edit.PolarDegrees = invalid;
            edit.DistancePixels = invalid;
            edit.RadiusDegrees = invalid;
            edit.RadiusPixels = invalid;
        }
        edit.ApplyTo(circle);
        Assert.Equal(8, edit.RadiusDegrees);
        Assert.Equal(20, edit.PolarDegrees);
        Assert.Equal(new Point(160, 120), circle.Attribute.Center);
        Assert.Equal(16, circle.Attribute.Radius);
    });
}
