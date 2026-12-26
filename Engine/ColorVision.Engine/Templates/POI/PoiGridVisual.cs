using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw.Rasterized;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Templates.POI;

// One list entry and one undo operation. The mask never participates in storage or sampling.
internal sealed class PoiGridVisual : RasterizedPoiLayer, IDrawingVisual
{
    internal const int MinimumCount = 10_000;
    public BaseProperties BaseAttribute { get; }
    public Pen Pen { get; set; } = new(Brushes.Red, 1);

    internal sealed record Layout(RasterizedPoiPoint[] Points, Size Size, bool Rectangle, BitmapSource? Mask);

    internal PoiGridVisual(Layout layout, int first)
        : base(layout.Points, layout.Size, layout.Rectangle, layout.Mask)
    {
        BaseAttribute = new() { Id = first, Name = $"POI × {Points.Length:N0}" };
    }

    public override string ToString() => IsRectangle
        ? $"▭ {SampleSize.Width} × {SampleSize.Height} px"
        : $"⌀ {SampleSize.Width} px";

    internal static Layout Prepare(int width, int height, Size size, bool rectangle, RasterizedPoiPoint[] points)
    {
        var bitmap = Rasterize(width, height, size.Width / 2,
            points.Select(p => new Point(p.X, p.Y)), [], Colors.Red, Colors.Red, rectangle ? size : null);
        return new(points, size, rectangle, bitmap);
    }

    internal IEnumerable<PoiPoint> GetDetails()
    {
        for (int i = 0; i < Points.Length; i++)
        {
            var p = Points.Span[i];
            yield return new PoiPoint(p.Id, -1, p.Name, IsRectangle ? PoiShape.Rect : PoiShape.Circle,
                p.X, p.Y, SampleSize.Width, SampleSize.Height);
        }
    }

    internal static Dictionary<int, Layout> PrepareStored(IReadOnlyList<PoiPoint> points, int width, int height)
    {
        Dictionary<int, Layout> grids = [];
        for (int start = 0, end; start <= points.Count - MinimumCount; start = end)
        {
            end = GeneratedRunEnd(points, start);
            if (end - start < MinimumCount) continue;
            var first = points[start];
            var data = new RasterizedPoiPoint[end - start];
            for (int i = start; i < end; i++)
            {
                var p = points[i];
                data[i - start] = new(p.PixX, p.PixY, p.Name, p.Id);
            }
            grids.Add(start, Prepare(width, height, new Size(first.PixWidth, first.PixHeight), first.PointType == PoiShape.Rect, data));
        }
        return grids;
    }

    // Templates store individual details. Recognize runs of generated points without
    // grouping named measurements, search corners or legacy top-left rectangles.
    private static int GeneratedRunEnd(IReadOnlyList<PoiPoint> points, int start)
    {
        PoiPoint first = points[start];
        if (first.PointType is not (PoiShape.Circle or PoiShape.Rect) || !(first.PixWidth > 0 && first.PixHeight > 0)
            || (first.PointType == PoiShape.Circle && first.PixWidth != first.PixHeight)) return start + 1;

        int end = start;
        while (end < points.Count)
        {
            var point = points[end];
            if (point.PointType != first.PointType || point.PixWidth != first.PixWidth || point.PixHeight != first.PixHeight
                || point.Name?.StartsWith("P_", StringComparison.Ordinal) != true || !int.TryParse(point.Name.AsSpan(2), out _)) break;
            end++;
        }
        return Math.Max(start + 1, end);
    }
}
