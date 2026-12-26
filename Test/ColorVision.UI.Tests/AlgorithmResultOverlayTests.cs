using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Documents;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.Presentation;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class AlgorithmResultOverlayTests
{
    [Fact]
    public void FovRendererCreatesSharedGeometryAndLabels()
    {
        WpfTestHost.Invoke(() =>
        {
            var context = CreateOverlayContext();
            FovMeasurement measurement = new()
            {
                Corners =
                [
                    new LuminousAreaPoint(10, 20),
                    new LuminousAreaPoint(210, 20),
                    new LuminousAreaPoint(210, 120),
                    new LuminousAreaPoint(10, 120)
                ],
                DirectionalHorizontalFovDegrees = 24.2096,
                DirectionalVerticalFovDegrees = 9.8688,
                DiagonalFovDegrees = 26.0354
            };

            FovOverlayRenderer.Render(
                context.ImageContext,
                context.DrawContext,
                measurement);

            Assert.Single(context.Canvas.Visuals.OfType<DVPolygon>());
            Assert.Equal(4, context.Canvas.Visuals.OfType<DVLine>().Count());
            DVCircleText[] labels = context.Canvas.Visuals.OfType<DVCircleText>().ToArray();
            Assert.Equal(7, labels.Length);
            Assert.Contains(labels, label => label.Attribute.Msg == "H 24.2096°");
            Assert.Contains(labels, label => label.Attribute.Msg == "V 9.8688°");
            Assert.Contains(labels, label => label.Attribute.Msg == "D 26.0354°");
            Assert.All(context.Canvas.Visuals.OfType<DrawingVisualBase>(), visual =>
                Assert.Equal(AlgorithmResultOverlay.FovTag, visual.BaseAttribute.Tag));
        });
    }

    [Fact]
    public void CurvedFovRendererUsesMeasuredContourAndCenterEndpoints()
    {
        WpfTestHost.Invoke(() =>
        {
            var context = CreateOverlayContext();
            FovMeasurement measurement = FovCalculator.Calculate(
                [new(10, 20), new(210, 20), new(210, 120), new(10, 120)], 9410, 74.2) with
            {
                Mode = FovMeasurementMode.CurvedBoundary,
                Corners = Array.Empty<LuminousAreaPoint>(),
                Boundary = new FovBoundaryGeometry
                {
                    Center = new(110, 70), Left = new(35, 70), Right = new(185, 70), Top = new(110, 35), Bottom = new(110, 105),
                    DiagonalPoints = [new(10, 20), new(210, 20), new(210, 120), new(10, 120)],
                    Contour = [new(10, 20), new(110, 35), new(210, 20), new(185, 70), new(210, 120), new(110, 105), new(10, 120), new(35, 70)]
                }
            };
            FovOverlayRenderer.Render(context.ImageContext, context.DrawContext, measurement);
            DVPolygon contour = Assert.Single(context.Canvas.Visuals.OfType<DVPolygon>());
            Assert.Equal(measurement.Boundary.Contour.Select(point => new Point(point.X, point.Y)), contour.Attribute.Points);
            var lines = context.Canvas.Visuals.OfType<DVLine>();
            Assert.Single(lines, line => line.Attribute.Points.SequenceEqual([new Point(35, 70), new Point(185, 70)]));
            Assert.Single(lines, line => line.Attribute.Points.SequenceEqual([new Point(110, 35), new Point(110, 105)]));
            Assert.Equal(3, context.Canvas.Visuals.OfType<DVCircleText>().Count());
        });
    }

    [Fact]
    public void GridRendererUsesMeasuredCoordinatesAndRejectsIncompleteOrUnorderedPoints()
    {
        WpfTestHost.Invoke(() =>
        {
            using DrawCanvas canvas = new();
            DrawEditorContext context = new(canvas, new Zoombox());
            Point[] points =
            [
                new(10, 20), new(60, 15), new(110, 20),
                new(5, 70), new(60, 70), new(115, 70),
                new(10, 120), new(60, 125), new(110, 120)
            ];
            GridDistortionOverlayRenderer.AppendLines(context, points, 3, 3, AlgorithmResultOverlay.GridDistortionTag);
            var segments = canvas.Visuals.OfType<DVLine>().SelectMany(line => line.Points.Zip(line.Points.Skip(1))).ToList();
            Assert.Equal(16, segments.Count);
            for (int i = 0; i < points.Length; i++)
            {
                if (i % 3 < 2) Assert.Contains((points[i], points[i + 1]), segments);
                if (i / 3 < 2) Assert.Contains((points[i], points[i + 3]), segments);
            }
            int[] corners = [0, 2, 8, 6, 0];
            for (int i = 1; i < corners.Length; i++)
                Assert.Contains((points[corners[i - 1]], points[corners[i]]), segments);
            AlgorithmResultOverlay.ClearTagged(context, AlgorithmResultOverlay.GridDistortionTag);

            GridDistortionOverlayRenderer.AppendLines(context, points.Take(8).ToArray(), 3, 3, AlgorithmResultOverlay.GridDistortionTag);
            (points[0], points[1]) = (points[1], points[0]);
            GridDistortionOverlayRenderer.AppendLines(context, points, 3, 3, AlgorithmResultOverlay.GridDistortionTag);
            Assert.Empty(canvas.Visuals.OfType<DVLine>());
        });
    }

    private static (ImageProcessingContext ImageContext, DrawEditorContext DrawContext, DrawCanvas Canvas) CreateOverlayContext()
    {
        DrawCanvas canvas = new();
        Zoombox zoombox = new()
        {
            Child = canvas,
            ContentMatrix = Matrix.Identity
        };
        DrawEditorContext drawContext = new(canvas, zoombox);
        ImageDocument document = new(canvas.Dispatcher);
        ImageProcessingContext imageContext = new(
            new ImageViewConfig(),
            canvas,
            Dispatcher.CurrentDispatcher,
            new ImageProcessingContextBinding
            {
                IsInitialized = () => false,
                GetDocumentInstanceId = () => document.Id,
                IsDisposed = () => document.IsDisposed,
                GetImageRevision = () => document.Revision,
                AcquireImageFrame = () => null,
                IsCurrentImageRevision = document.IsCurrent,
                NotifySourcePixelsChanged = () => { },
                CommitSourcePixels = _ => { },
                GetViewBitmapSource = () => null,
                SetViewBitmapSource = _ => { },
                GetSelectedLayerSourceChannelIndex = () => -1,
                SetImageSource = _ => { },
                UpdateZoomAndScale = () => { }
            }, ImageAlgorithmPlatform.Runtime, new ImagePresentation(document, canvas));
        drawContext.ProcessingContext = imageContext;
        return (imageContext, drawContext, canvas);
    }
}
