using ColorVision.Engine.Services.POI;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw.Special;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Media
{
    public enum MagnigifierType
    {
        [System.ComponentModel.Description("圆形")]
        Circle,
        [System.ComponentModel.Description("矩形")]
        Rect,
        [System.ComponentModel.Description("椭圆")]
        Ellipse
    }


    internal sealed class CvcieMouseMagnifierManager : IEditorToggleToolBase, IDescribedEditorTool, IDisposable
    {
        private static readonly Typeface LabelTypeface = new("Arial");
        private readonly EditorContext _context;
        private readonly CvcieProbeUpdates _updates;
        private readonly DrawingVisual _overlay = new() { Effect = new DropShadowEffect { Opacity = 0.5 } };
        private readonly SolidColorBrush _background = new(Color.FromArgb(0xAA, 0, 0, 0));
        private DrawCanvas Image => _context.DrawCanvas;

        public CvcieMouseMagnifierManager(
            EditorContext editorContext,
            Func<PoiMeasurementPoint, CancellationToken, ValueTask<CvcieProbeResult?>> calculatePoi)
        {
            _context = editorContext;
            _updates = new CvcieProbeUpdates(editorContext.ImageView, calculatePoi, RenderSample);
            ToolBarLocal = ToolBarLocal.Top;
            Order = 0;
            Icon = IEditorToolFactory.TryFindResource("DrawingImageMouse");
        }

        public override string? GuidId => EditorToolSlots.Magnifier;
        public EditorToolDescriptor Descriptor { get; } = new("calibrated.magnifier", EditorToolSlots.Magnifier) { AllowControlReuse = true };

        public override bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value)
                {
                    return;
                }

                _isChecked = value;
                DrawVisualImageControl(_isChecked);
                if (value)
                {
                    _context.MouseInfoProvider.PixelSampleChanged += _updates.OnPixelSampleChanged;
                    Image.MouseEnter += MouseEnter;
                    Image.MouseLeave += MouseLeave;
                }
                else
                {
                    _updates.Reset();
                    _context.MouseInfoProvider.PixelSampleChanged -= _updates.OnPixelSampleChanged;
                    Image.MouseEnter -= MouseEnter;
                    Image.MouseLeave -= MouseLeave;
                }
                OnPropertyChanged();
            }
        }
        private bool _isChecked;

        public void MouseEnter(object sender, MouseEventArgs e) => DrawVisualImageControl(true);

        public void MouseLeave(object sender, MouseEventArgs e)
        {
            _updates.Reset();
            DrawVisualImageControl(false);
        }

        private void RenderSample(ImagePixelSample pixelSample, PoiMeasurementPoint point, CvcieProbeResult result)
        {
            if (Image.Source is not BitmapSource) return;

            (int channels, PoiMeasurementResult measurement) = result;
            Point center = pixelSample.ViewPosition;
            Matrix matrix = _context.Zoombox.ContentMatrix;
            using DrawingContext dc = _overlay.RenderOpen();
            DrawOutline(new Pen(Brushes.Black, 2 / matrix.M11));
            DrawOutline(new Pen(Brushes.White, 1 / matrix.M11));

            // Keep labels at screen size while the sampling outline scales with the image.
            double scaleX = 1 / matrix.M11, scaleY = 1 / matrix.M22;
            dc.PushTransform(new MatrixTransform(scaleX, matrix.M12, matrix.M21, scaleY, (1 - scaleX) * center.X, (1 - scaleY) * center.Y));
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            double dpi = VisualTreeHelper.GetDpi(_overlay).PixelsPerDip;
            FormattedText Label(string text) => new(text, culture, FlowDirection.LeftToRight, LabelTypeface, 10, Brushes.White, dpi);

            var value = Label(pixelSample.ValueText);
            var coordinates = Label(pixelSample.CoordinateText);
            var primary = Label(channels == 1 ? $"Y:{measurement.Y:F4}" : $"X:{measurement.X:F1},Y:{measurement.Y:F1},Z:{measurement.Z:F1}");
            var chroma = channels == 1 ? null : Label($"x:{measurement.ChromaX:F4},y:{measurement.ChromaY:F4},u:{measurement.U:F2},v:{measurement.V:F2}");
            double width = Math.Max(Math.Max(value.Width, coordinates.Width), Math.Max(primary.Width, chroma?.Width ?? 0));
            dc.DrawRectangle(_background, null, new Rect(center.X, center.Y + 27, width + 12, 60));
            dc.DrawText(value, new Point(center.X + 6, center.Y + 31));
            dc.DrawText(coordinates, new Point(center.X + 6, center.Y + 44));
            dc.DrawText(primary, new Point(center.X + 6, center.Y + 57));
            if (chroma != null) dc.DrawText(chroma, new Point(center.X + 6, center.Y + 70));
            dc.Pop();

            void DrawOutline(Pen pen)
            {
                double halfWidth = point.Width / 2.0, halfHeight = point.Height / 2.0;
                if (point.Shape is PoiMeasurementShape.Circle or PoiMeasurementShape.Ellipse)
                    dc.DrawEllipse(Brushes.Transparent, pen, center, halfWidth, point.Shape == PoiMeasurementShape.Circle ? halfWidth : halfHeight);
                else if (point.Shape == PoiMeasurementShape.Rect)
                    dc.DrawRectangle(Brushes.Transparent, pen, new Rect(center.X - halfWidth, center.Y - halfHeight, point.Width, point.Height));
            }
        }

        private void DrawVisualImageControl(bool visible)
        {
            if (Image.ContainsVisual(_overlay) == visible) return;
            if (visible) Image.AddOverlayVisual(_overlay);
            else Image.RemoveOverlayVisual(_overlay);
        }

        public void Dispose()
        {
            IsChecked = false;
            GC.SuppressFinalize(this);
        }
    }
}
