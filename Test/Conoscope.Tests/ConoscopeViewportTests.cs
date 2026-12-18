using Conoscope.Core;
using Conoscope.Presentation;
using OpenCvSharp;
using System.Reflection;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace Conoscope.Tests;

public sealed class ConoscopeViewportTests
{
    [Fact]
    public void PolarGeometryUsesOriginalPixelsAndProbeRequiresMatchingXyz()
    {
        using var y = new Mat(240, 320, MatType.CV_32FC1, Scalar.All(1));
        using var x = y.Clone();
        using var wrongSize = new Mat(240, 240, MatType.CV_32FC1);
        x.Set(120, 220, 2f);
        var profile = ConoscopeModelProfile.CreateDefault(ConoscopeModelType.VA60);
        using var preview = new ConoscopeViewport();
        var state = new ConoscopeViewState { UsePseudoColorRangeLimit = false };
        Assert.False(preview.TryUpdateOverlayGeometry(profile));
        var bitmap = preview.Render(new(null, y, null), profile, state).Bitmap;
        Assert.Equal((320, 240), (bitmap.PixelWidth, bitmap.PixelHeight));
        Assert.Equal(new Rect(40, 0, 240, 240), preview.CircleBounds);
        var position = new Point(220.2, 120);
        Assert.False(preview.TrySample(position, new(null, y, null), out _));
        Assert.False(preview.TrySample(position, new(x, y, wrongSize), out _));
        ConoscopeChannels values = new(x, y, y);
        Assert.False(preview.TrySample(new(double.NaN, 120), values, out _));
        Assert.True(preview.TrySample(position, values, out var sample));
        Assert.Equal((220, 120), (sample.PixelX, sample.PixelY));
        Assert.Equal(0.5, sample.Chromaticity.x, 8);
        Assert.Equal(30.1, sample.Polar, 8);

        profile.ManualConoscopeCoefficient = 1.5;
        Assert.True(preview.TryUpdateOverlayGeometry(profile));
        Assert.Equal(new Rect(70, 30, 180, 180), preview.CircleBounds);
        Assert.True(preview.TrySample(new(220, 120), values, out sample));
        Assert.Equal(40, sample.Polar, 8);
        preview.Reset();
        Assert.False(preview.HasImage);
        Assert.True(preview.CircleBounds.IsEmpty);
        Assert.False(preview.TrySample(position, values, out _));
        Assert.False(x.IsDisposed);
        Assert.False(y.IsDisposed);
    }

    [Fact]
    public void RangeAndProjectionAreReusedOnlyWhileNeeded()
    {
        using var plane = new Mat(240, 240, MatType.CV_32FC1, Scalar.All(1));
        plane.Set(0, 0, 123f);
        var channels = new ConoscopeChannels(plane, plane, plane);
        var profile = ConoscopeModelProfile.CreateDefault(ConoscopeModelType.VA60);
        using var preview = new ConoscopeViewport();
        var state = new ConoscopeViewState { CoordinateSystem = ConoscopeCoordinateSystem.HorizontalVertical };
        Assert.Equal(1, preview.Render(channels, profile, state).MaxValue);
        var map = Cached<ConoscopeHorizontalVerticalProjection>(preview, "projection");
        var inside = Cached<Mat>(preview, "insideMask");
        var outside = Cached<Mat>(preview, "outsideMask");
        state.UsePseudoColor = false;
        preview.Render(channels, profile, state);
        Assert.Same(map, Cached<ConoscopeHorizontalVerticalProjection>(preview, "projection"));
        Assert.Same(inside, Cached<Mat>(preview, "insideMask"));
        Assert.Same(outside, Cached<Mat>(preview, "outsideMask"));
        Assert.False(preview.TrySample(new(0, 0), channels, out _));
        Assert.True(preview.TrySample(new(180, 120), channels, out var sample));
        Assert.Equal(30, sample.Horizontal, 8);
        Assert.Equal((180, 120), (sample.PixelX, sample.PixelY));

        state.UsePseudoColorRangeLimit = false;
        Assert.Equal(123, preview.Render(channels, profile, state).MaxValue);
        Assert.True(inside.IsDisposed && outside.IsDisposed);
        Assert.False(map.InvalidMask.IsDisposed);
        Assert.False(preview.TryUpdateOverlayGeometry(profile));
        state.CoordinateSystem = ConoscopeCoordinateSystem.Polar;
        preview.Render(channels, profile, state);
        Assert.True(map.InvalidMask.IsDisposed);
        Assert.True(preview.TryUpdateOverlayGeometry(profile));

        state.UsePseudoColorRangeLimit = true;
        state.CoordinateSystem = ConoscopeCoordinateSystem.EastPolar;
        preview.Render(channels, profile, state);
        map = Cached<ConoscopeHorizontalVerticalProjection>(preview, "projection");
        inside = Cached<Mat>(preview, "insideMask");
        outside = Cached<Mat>(preview, "outsideMask");
        preview.Reset();
        Assert.True(inside.IsDisposed && outside.IsDisposed && map.InvalidMask.IsDisposed);
        Assert.False(plane.IsDisposed);
    }

    [Theory]
    [InlineData(ConoscopeCoordinateSystem.Polar)]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar)]
    public void FailedRenderPreservesTheDisplayedGeometryAndMaskPolicy(ConoscopeCoordinateSystem initial)
    {
        using var plane = new Mat(240, 240, MatType.CV_32FC1, Scalar.All(1));
        var channels = new ConoscopeChannels(plane, plane, plane);
        using var preview = new ConoscopeViewport();
        var state = new ConoscopeViewState { CoordinateSystem = initial };
        var profile = ConoscopeModelProfile.CreateDefault(ConoscopeModelType.VA60);
        preview.Render(channels, profile, state);
        var original = preview.Source;
        var position = new Point(180, 120);
        Assert.True(preview.TrySample(position, channels, out var before));
        state.UsePseudoColorRangeLimit = false;
        state.CoordinateSystem = ConoscopeCoordinateSystem.EastPolar;
        state.DisplayChannel = ExportChannel.Contrast; // No contrast reference loaded.
        var alternate = ConoscopeModelProfile.CreateDefault(ConoscopeModelType.VA80);
        Assert.Throws<InvalidOperationException>(() => preview.Render(channels, alternate, state));
        Assert.False(preview.TryUpdateOverlayGeometry(alternate));
        Assert.Equal(initial, preview.CoordinateSystem);
        Assert.Equal(original, preview.Source);
        Assert.True(preview.TrySample(position, channels, out var after));
        Assert.Equal(before, after);

        state.DisplayChannel = ExportChannel.Y;
        preview.Render(channels, alternate, state);
        Assert.Equal(state.CoordinateSystem, preview.CoordinateSystem);
        Assert.True(preview.TrySample(position, channels, out after));
        Assert.Equal(40, after.Horizontal, 8);
    }

    // Observe the actual native resource wrappers without adding public cache accessors.
    private static T Cached<T>(ConoscopeViewport preview, string name) =>
        Assert.IsType<T>(typeof(ConoscopeViewport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(preview));
}
