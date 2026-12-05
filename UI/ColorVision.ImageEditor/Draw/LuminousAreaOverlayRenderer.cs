using ColorVision.Core;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Draw
{
    public static class LuminousAreaOverlayRenderer
    {
        /// <summary>Renders the measured contour and its enclosing quadrilateral in original image coordinates.</summary>
        public static void RenderContour(
            ImageProcessingContext imageContext,
            DrawEditorContext drawContext,
            IReadOnlyList<LuminousAreaPoint> contour,
            IReadOnlyList<LuminousAreaPoint> enclosure)
        {
            const string tag = AlgorithmResultOverlay.FindLuminousAreaTag;
            AlgorithmResultOverlay.ClearTagged(drawContext, tag);
            double scaleX = LuminousAreaDetector.GetPixelToDipScale(imageContext.Config.GetProperties<double>(ImageViewPropertyKeys.DpiX));
            double scaleY = LuminousAreaDetector.GetPixelToDipScale(imageContext.Config.GetProperties<double>(ImageViewPropertyKeys.DpiY));
            Point Position(LuminousAreaPoint point) => new(point.X * scaleX, point.Y * scaleY);

            double zoom = AlgorithmResultOverlay.GetZoom(drawContext);
            Point[] quadrilateral = enclosure.Select(Position).ToArray();
            Pen envelopePen = new(Brushes.Orange, 1 / zoom) { DashStyle = DashStyles.Dash };
            for (int index = 0; index < quadrilateral.Length; index++)
            {
                AlgorithmResultOverlay.AddLine(drawContext, quadrilateral[index], quadrilateral[(index + 1) % quadrilateral.Length],
                    envelopePen.CloneCurrentValue(), tag);
            }

            AlgorithmResultOverlay.AddPolygon(drawContext, contour.Select(Position).ToArray(), new Pen(Brushes.DeepSkyBlue, 1.5 / zoom), tag);
        }
    }
}
