using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ProjectARVRPro.Process.Distortion
{
    internal static class DistortionResultOverlay
    {
        public static void Render(ImageView imageView, DistortionViewTestResult? result, bool drawGrid)
        {
            const string tag = AlgorithmResultOverlay.GridDistortionTag;
            var drawContext = imageView.EditorContext.DrawEditorContext;
            AlgorithmResultOverlay.ClearTagged(drawContext, tag);
            if (result?.Points is not { Count: > 0 } points) return;

            int rows = result.GridRows, columns = result.GridColumns;
            bool localGrid = rows is >= 3 and <= 15 && columns is >= 3 and <= 15 && rows * columns == points.Count;
            if (!localGrid && points.Count == 9 && rows == 0 && columns == 0)
                rows = columns = 3;
            var bitmap = imageView.ViewBitmapSource as BitmapSource;
            bool complete = true;
            for (int i = 0; i < points.Count; i++)
            {
                var point = points[i];
                if (!ProcessExtensions.TryCreateOverlayPoint(point.X, point.Y, out var center) || point.X < 0 || point.Y < 0
                    || (bitmap != null && (point.X >= bitmap.PixelWidth || point.Y >= bitmap.PixelHeight)))
                {
                    complete = false;
                    continue;
                }

                if (localGrid)
                {
                    int row = i / columns, col = i % columns;
                    bool reference = (row == 0 || row == rows / 2 || row == rows - 1)
                        && (col == 0 || col == columns / 2 || col == columns - 1);
                    // The label is vertically centered on the marker. Offset it below the horizontal line.
                    AlgorithmResultOverlay.AddLabel(drawContext, center, $"\n\n  ({row + 1},{col + 1})",
                        reference ? Brushes.OrangeRed : Brushes.DeepSkyBlue, tag);
                }
                else
                {
                    var circle = new DVCircleText(new CircleTextProperties
                    {
                        Center = center, Radius = 200, Brush = Brushes.Transparent, Pen = new Pen(Brushes.Red, 1), Tag = tag,
                        Text = $"{Environment.NewLine} X:{point.X:F0}{Environment.NewLine}Y:{point.Y:F0}",
                    });
                    circle.TextAttribute.FontSize = 20;
                    circle.Render();
                    drawContext.DrawCanvas.AddOverlayVisual(circle);
                }
            }
            if (drawGrid && complete)
                GridDistortionOverlayRenderer.AppendLines(drawContext, points.Select(p => new System.Windows.Point(p.X, p.Y)).ToArray(), rows, columns, tag);
        }
    }
}
