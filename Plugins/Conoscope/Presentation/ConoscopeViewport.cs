using Conoscope.ApplicationServices.Analysis;
using Conoscope.Core;
using OpenCvSharp;
using System;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace Conoscope.Presentation;

internal readonly record struct ConoscopePixelSample(
    int PixelX, int PixelY, ConoscopeXyzValue Xyz, ConoscopeChromaticity Chromaticity,
    double Horizontal, double Vertical, double Polar, double Azimuth);

/// <summary>
/// Per-document preview. Owns only render caches, never XYZ or the host bitmap.
/// The same reverse map drives rendering and pointer readout until a new image succeeds.
/// </summary>
internal sealed class ConoscopeViewport : IDisposable
{
    private ConoscopeHorizontalVerticalProjection? projection;
    private Mat? insideMask;
    private Mat? outsideMask;
    private (int Width, int Height, int X, int Y, int Radius) maskKey;
    private int sourceWidth;
    private int sourceHeight;
    private bool renderedWithMask;

    public bool HasImage => sourceWidth > 0;
    public ConoscopeSourceGeometry Source { get; private set; }
    public ConoscopeCoordinateSystem CoordinateSystem => projection?.CoordinateSystem ?? ConoscopeCoordinateSystem.Polar;
    public int Width => projection?.OutputSize ?? sourceWidth;
    public int Height => projection?.OutputSize ?? sourceHeight;
    public Point Center => projection?.OutputCenter ?? Source.Center;
    public int Radius => projection == null ? Source.Radius : (int)Math.Round(projection.OutputRadius);
    public double PixelsPerDegree => projection?.OutputPixelsPerDegree ?? Source.PixelsPerDegree;

    public Rect CircleBounds
    {
        get
        {
            if (!HasImage || Radius <= 0) return Rect.Empty;
            Rect bounds = new(Center.X - Radius, Center.Y - Radius, 2d * Radius, 2d * Radius);
            bounds.Intersect(new Rect(0, 0, Width, Height));
            return bounds;
        }
    }

    // Only the overlay depends on the model in an unmasked Polar preview.
    public bool TryUpdateOverlayGeometry(ConoscopeModelProfile profile)
    {
        if (!HasImage || projection != null || renderedWithMask) return false;
        Source = ConoscopeSourceGeometry.FromImage(profile, sourceWidth, sourceHeight);
        return true;
    }

    public ConoscopePseudoColorRenderResult Render(ConoscopeChannels channels, ConoscopeModelProfile profile, ConoscopeViewState state)
    {
        Mat y = channels.Y ?? throw new InvalidOperationException(Properties.Resources.MsgLoadImageFirst);
        int width = y.Width, height = y.Height;
        var source = ConoscopeSourceGeometry.FromImage(profile, width, height);
        UpdateMasks(width, height, source, state.UsePseudoColorRangeLimit);

        var next = GetProjection(source, width, height, state.CoordinateSystem);
        ConoscopePseudoColorRenderResult result;
        try
        {
            result = ConoscopePseudoColorRenderer.Render(channels.X ?? y, y, channels.Z ?? y,
                state.DisplayChannel, state.PseudoColorMap, channels.CreateColorDifferenceMat, channels.CreateContrastMat,
                state.UsePseudoColor, insideMask, outsideMask, next);
        }
        catch
        {
            if (!ReferenceEquals(next, projection)) next?.Dispose();
            throw;
        }

        if (!ReferenceEquals(projection, next)) projection?.Dispose();
        projection = next;
        Source = source;
        sourceWidth = width;
        sourceHeight = height;
        renderedWithMask = insideMask != null;
        return result;
    }

    private ConoscopeHorizontalVerticalProjection? GetProjection(
        ConoscopeSourceGeometry source, int width, int height, ConoscopeCoordinateSystem system)
    {
        if (!ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(system)) return null;
        if (projection?.CoordinateSystem == system && Source == source && sourceWidth == width && sourceHeight == height)
            return projection;
        return ConoscopeHorizontalVerticalProjection.Create(width, height, source.Center, source.PixelsPerDegree, source.MaxAngle, system);
    }

    private void UpdateMasks(int width, int height, ConoscopeSourceGeometry source, bool limitRange)
    {
        double radiusPixels = source.MaxAngle * source.PixelsPerDegree;
        if (!limitRange || !double.IsFinite(radiusPixels) || radiusPixels <= 0)
        {
            ReleaseMasks();
            return;
        }

        int x = (int)Math.Round(source.Center.X), y = (int)Math.Round(source.Center.Y);
        int radius = Math.Max(1, source.Radius);
        var key = (width, height, x, y, radius);
        if (insideMask != null && maskKey == key) return;

        // Release both full-resolution planes before allocating a replacement pair.
        ReleaseMasks();
        try
        {
            insideMask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
            Cv2.Circle(insideMask, new OpenCvSharp.Point(x, y), radius, Scalar.All(255), -1, LineTypes.Link8);
            outsideMask = new Mat();
            Cv2.BitwiseNot(insideMask, outsideMask);
            maskKey = key;
        }
        catch
        {
            ReleaseMasks();
            throw;
        }
    }

    public bool TrySample(Point position, ConoscopeChannels channels, out ConoscopePixelSample sample)
    {
        sample = default;
        if (!HasImage || !double.IsFinite(position.X) || !double.IsFinite(position.Y)
            || channels.Y == null || channels.Y.Width != sourceWidth || channels.Y.Height != sourceHeight
            || !channels.MatchesSize(channels.X) || !channels.MatchesSize(channels.Z))
            return false;

        Point pixel = position;
        double horizontal, vertical, polar, azimuth;
        if (projection != null)
        {
            if (!projection.TryMapDisplayPointToSource(position, out pixel, out horizontal, out vertical, out polar, out azimuth))
                return false;
        }
        else
        {
            if (Radius <= 0) return false;
            azimuth = FocusPointMeasurementService.GetFullAzimuthAngle(position, Center);
            polar = FocusPointMeasurementService.GetPolarRadiusAngle(position, Center, Radius, Source.MaxAngle);
            horizontal = vertical = double.NaN;
        }

        int x = Math.Clamp((int)Math.Round(pixel.X), 0, sourceWidth - 1);
        int y = Math.Clamp((int)Math.Round(pixel.Y), 0, sourceHeight - 1);
        var xyz = new ConoscopeXyzValue(channels.X.At<float>(y, x), channels.Y.At<float>(y, x), channels.Z.At<float>(y, x));
        sample = new(x, y, xyz, ConoscopeColorimetry.Calculate(xyz.X, xyz.Y, xyz.Z), horizontal, vertical, polar, azimuth);
        return true;
    }

    private void ReleaseMasks()
    {
        insideMask?.Dispose();
        outsideMask?.Dispose();
        insideMask = outsideMask = null;
    }

    public void Reset()
    {
        ReleaseMasks();
        projection?.Dispose();
        projection = null;
        Source = default;
        sourceWidth = sourceHeight = 0;
        renderedWithMask = false;
    }

    public void Dispose() => Reset();
}
