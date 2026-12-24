using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.BlobAnalysis;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.CircleFit;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ContourAnalysis;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.DistortionP9;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindCross;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLightBeads;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLuminousArea;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.GridDistortion;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageComparison;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageProfile;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.LineFit;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.RoiStatistics;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SubpixelEdge;
using ColorVision.ImageEditor.Tooling;
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>Project the built-in shape commands as choices on the same measurement. Plugin commands keep their identity.</summary>
internal static class WorkbenchRegion
{
    internal static bool HasVariants(AnalysisAction action) => action.Provider is RoiStatisticsContextMenu or
        ImageComparisonContextMenu or BlobAnalysisContextMenu or ContourAnalysisContextMenu or
        ImageProfileContextMenu or SubpixelEdgeContextMenu;

    internal static string Title(AnalysisAction action) =>
        HasVariants(action) ? action.Title.Split(" · ", 2)[0] : action.Title;

    // Each of the built-in shape providers represents one algorithm, regardless of UI language or selected shape.
    internal static string DraftId(AnalysisAction action) => HasVariants(action) ? string.Empty : action.Id;

    internal static bool HasOptionalRectangle(AnalysisAction? action, object? draft, AnalysisWorkbenchEditor? extension) =>
        extension?.RunWithRectangleAsync != null || draft is WorkbenchToolEditor { SupportsRectangle: true } ||
        action?.Provider switch
        {
            CMFindLuminousArea or CMFindCrossLocal or CMGridDistortion or CMFindLightBeads or CMDistortionP9 or CMStripeMtf => true,
            AlgorithmsContextMenu when draft is ArtculationConfig or BmwSfrRoiSettings => true,
            AlgorithmsContextMenu menu => menu.GetWorkbenchDescriptor(action.Id)?.SupportsRectangleRoi == true,
            _ => false
        };

    internal static SelectShapeType? Shape(AnalysisAction action) => action.Provider switch
    {
        AlgorithmsContextMenu when action.Id == "SFR" => SelectShapeType.Rectangle,
        LineFitContextMenu or CircleFitContextMenu => SelectShapeType.Polygon,
        _ when HasVariants(action) => action.Id switch
        {
            "ImageProfileHorizontal" or "ImageProfileVertical" or "SubpixelEdgeHorizontal" or "SubpixelEdgeVertical"
                or "RoiStatisticsRectangle" or "ImageComparisonRectangle" or "BlobAnalysisRectangle" or "ContourAnalysisRectangle" => SelectShapeType.Rectangle,
            "RoiStatisticsCircle" or "ImageComparisonCircle" or "BlobAnalysisCircle" or "ContourAnalysisCircle" => SelectShapeType.Circle,
            "ImageProfilePolyline" or "SubpixelEdgePolyline" or "RoiStatisticsPolygon" or "ImageComparisonPolygon"
                or "BlobAnalysisPolygon" or "ContourAnalysisPolygon" => SelectShapeType.Polygon,
            _ => null
        },
        _ => null
    };

    internal static bool IsPath(AnalysisAction action) =>
        action.Provider is LineFitContextMenu or CircleFitContextMenu or ImageProfileContextMenu or SubpixelEdgeContextMenu;

    internal static string VariantLabel(AnalysisAction action) => Get(action.Id switch
    {
        "ImageProfileHorizontal" or "SubpixelEdgeHorizontal" => "水平",
        "ImageProfileVertical" or "SubpixelEdgeVertical" => "垂直",
        "ImageProfilePolyline" or "SubpixelEdgePolyline" => "折线",
        _ => Shape(action) switch
        {
            SelectShapeType.Rectangle => "矩形",
            SelectShapeType.Circle => "圆形",
            SelectShapeType.Polygon => "多边形",
            _ => "全图"
        }
    });

    // Snapshot drawing coordinates before opening a menu. Each algorithm retains its own clipping policy.
    internal static bool TryRectangle(ImageProcessingContext image, object target, out Rect bounds, out ImageSelectionScope scope,
        bool requireContained = false)
    {
        bounds = Rect.Empty;
        scope = null!;
        if (target is not IRectangle { Rect: { Width: > 0, Height: > 0 } rect } || !ShapeGeometry.IsFinite(rect) ||
            target is Visual visual && !image.ImageShow.ContainsVisual(visual) ||
            target is RegionProperties { Rotation: not 0 } or IDrawingVisual { BaseAttribute: RegionProperties { Rotation: not 0 } }
                or IDrawingVisualDatum { BaseAttribute: RegionProperties { Rotation: not 0 } } ||
            TransientRoiSelectionSession.CaptureSourceScope(image) is not { HasPixels: true } current ||
            rect.Right <= 0 || rect.Bottom <= 0 || rect.Left >= current.CanvasWidth || rect.Top >= current.CanvasHeight)
            return false;
        if (requireContained && !TryContainedPixels(current, rect, out _)) return false;
        bounds = rect;
        scope = current;
        return true;
    }

    private static bool TryContainedPixels(ImageSelectionScope scope, Rect rect, out Int32Rect pixels)
    {
        try { pixels = scope.PixelBounds(rect); }
        catch (OverflowException) { pixels = default; return false; }
        return pixels.X >= 0 && pixels.Y >= 0 && pixels.Width > 0 && pixels.Height > 0 &&
            pixels.X <= scope.PixelWidth - pixels.Width && pixels.Y <= scope.PixelHeight - pixels.Height;
    }

    // Existing template and bead drawing commands round the origin and extent independently.
    internal static bool TryRoundedRectangle(ImageProcessingContext image, object target, out RoiRect pixels, out ImageSelectionScope scope)
    {
        pixels = default;
        if (!TryRectangle(image, target, out var bounds, out scope)) return false;
        double sx = scope.DpiX / 96, sy = scope.DpiY / 96;
        double x = Math.Round(bounds.X * sx), y = Math.Round(bounds.Y * sy);
        double right = Math.Min(scope.PixelWidth, x + Math.Round(bounds.Width * sx));
        double bottom = Math.Min(scope.PixelHeight, y + Math.Round(bounds.Height * sy));
        double left = Math.Max(0, x), top = Math.Max(0, y);
        if (!(right > left && bottom > top)) return false;
        pixels = new((int)left, (int)top, (int)(right - left), (int)(bottom - top));
        return true;
    }

    internal static Rect CanvasBounds(RoiRect pixels, ImageSelectionScope scope) =>
        new(pixels.X * 96d / scope.DpiX, pixels.Y * 96d / scope.DpiY,
            pixels.Width * 96d / scope.DpiX, pixels.Height * 96d / scope.DpiY);

    internal static SelectResult Rectangle(Rect bounds, ImageSelectionScope scope) => new()
    {
        ShapeType = SelectShapeType.Rectangle,
        SourceScope = scope,
        Rect = bounds,
        Center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2)
    };

    internal static MenuItem RectangleItem(ImageProcessingContext image, string actionId, string header, Rect bounds, ImageSelectionScope scope)
    {
        MenuItem item = new() { Header = header };
        item.Click += (_, _) => AnalysisWorkbenchTool.Open(image, WorkbenchMode.Analysis, actionId, Rectangle(bounds, scope));
        return item;
    }

    // Read only editable, selected geometry. Never silently convert an ellipse or a rotated box to its bounds.
    internal static SelectResult? FromDrawing(EditorContext editor, SelectShapeType shape, bool path)
    {
        if (editor.DrawEditorContext.SelectionVisual?.PrimarySelectedVisual is not IDrawingVisual drawing ||
            !editor.DrawingVisualLists.Contains(drawing) ||
            TransientRoiSelectionSession.CaptureSourceScope(editor.ProcessingContext) is not { HasPixels: true } scope) return null;
        var result = new SelectResult { SourceScope = scope, ShapeType = shape };
        switch (shape, drawing.BaseAttribute)
        {
            case (SelectShapeType.Rectangle, RectangleProperties { Rotation: 0 } rectangle) when !rectangle.Rect.IsEmpty:
                return Rectangle(rectangle.Rect, scope);
            case (SelectShapeType.Circle, CircleProperties circle) when circle.Radius > 0 && circle.RadiusX == circle.RadiusY:
                var r = circle.Radius;
                result.Center = circle.Center;
                result.Radius = r;
                result.Rect = new Rect(circle.Center.X - r, circle.Center.Y - r, 2 * r, 2 * r);
                break;
            case (SelectShapeType.Polygon, LineProperties line) when path && TransientRoiSelectionSession.IsValidPolyline(line.Points):
                result.Points = [.. line.Points];
                break;
            case (SelectShapeType.Polygon, PolygonProperties { Rotation: 0 } polygon) when
                (path ? TransientRoiSelectionSession.IsValidPolyline(polygon.Points)
                      : polygon.IsClosed && TransientRoiSelectionSession.IsValidPolygon(polygon.Points)):
                result.Points = [.. polygon.Points];
                break;
            default:
                return null;
        }
        if (shape == SelectShapeType.Polygon)
        {
            result.Rect = Rect.Empty;
            foreach (Point p in result.Points) result.Rect = Rect.Union(result.Rect, p);
        }
        return result;
    }

    // Display metrology rejects an overhanging search box. Other adapters clip to the image first.
    internal static bool IsOutsideSearchArea(AnalysisAction? action, SelectResult? region, out Int32Rect requested)
    {
        requested = default;
        return region is { ShapeType: SelectShapeType.Rectangle, SourceScope: { } source } &&
            action?.Provider is AlgorithmsContextMenu && DisplayMetrologyIds.All.Any(id => id.Value == action.Id) &&
            !TryContainedPixels(source, region.Rect, out requested);
    }

    internal static string Describe(SelectResult region, AnalysisAction action)
    {
        if (region.ShapeType == SelectShapeType.Polygon)
            return IsPath(action) ? Format($"折线 · {region.Points.Count} 点") : Format($"多边形 · {region.Points.Count} 点");
        if (region.ShapeType == SelectShapeType.Circle && region.SourceScope is { } scope)
        {
            var center = $"({region.Center.X * scope.DpiX / 96:0.#}, {region.Center.Y * scope.DpiY / 96:0.#})";
            double rx = region.Radius * scope.DpiX / 96, ry = region.Radius * scope.DpiY / 96;
            return Math.Abs(rx - ry) < .05 ? $"{center}   R {rx:0.#} px" : $"{center}   R {rx:0.#} × {ry:0.#} px";
        }
        if (IsOutsideSearchArea(action, region, out var requested))
            return requested.IsEmpty ? Get("越界") : $"{Get("越界")} · ({requested.X}, {requested.Y})   {requested.Width} × {requested.Height} px";
        var box = WorkbenchRun.PixelRectangle(region);
        return $"({box.X}, {box.Y})   {box.Width} × {box.Height} px";
    }

    // Show the saved snapshot independently of the original drawing, which may since have moved.
    internal static IDisposable Preview(EditorContext editor, AnalysisAction action, SelectResult region, bool closePath)
    {
        var scope = region.SourceScope!;
        var rect = region.Rect;
        Geometry outline;
        if (action.Id == "ImageProfileHorizontal")
            outline = new LineGeometry(new Point(0, region.Center.Y), new Point(scope.CanvasWidth, region.Center.Y));
        else if (action.Id == "ImageProfileVertical")
            outline = new LineGeometry(new Point(region.Center.X, 0), new Point(region.Center.X, scope.CanvasHeight));
        else if (region.ShapeType == SelectShapeType.Circle)
            outline = new EllipseGeometry(region.Center, region.Radius, region.Radius);
        else if (region.ShapeType == SelectShapeType.Polygon)
        {
            var path = new StreamGeometry();
            using var context = path.Open();
            context.BeginFigure(region.Points[0], false, closePath || !IsPath(action));
            for (int i = 1; i < region.Points.Count; i++) context.LineTo(region.Points[i], true, false);
            outline = path;
        }
        else outline = new RectangleGeometry(Rect.Intersect(rect, new Rect(0, 0, scope.CanvasWidth, scope.CanvasHeight)));
        var visual = new DrawingVisual();
        double zoom = editor.DrawEditorContext.ZoomRatio;
        double width = double.IsFinite(zoom) && zoom > 0 ? 1.5 / zoom : 1.5;
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawGeometry(null, new Pen(Brushes.Black, width * 1.5), outline);
            drawing.DrawGeometry(null, new Pen(Brushes.DeepSkyBlue, width) { DashStyle = DashStyles.Dash }, outline);
        }
        return AlgorithmOverlayRenderer.RegisterVisual(editor.ProcessingContext,
            new AlgorithmOverlayArtifact("ImageView.Workbench.RegionPreview", AlgorithmOverlayLifetime.Transient, []), visual);
    }
}
