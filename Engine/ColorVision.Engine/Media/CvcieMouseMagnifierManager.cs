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
        private readonly EditorContext _context;
        private readonly ImageMouseInfoProvider _mouseInfoProvider;
        private readonly CvcieProbeUpdates _updates;
        private readonly Func<bool> _showDateFilePath;
        private readonly Func<int, int, (int pointIndex, int listIndex)> _findNearbyPoints;
        private readonly Func<CvcieMouseProbeOptions> _getOptions;
        private DrawingVisual DrawVisualImage { get; } = new DrawingVisual();
        private Zoombox ZoomboxSub => _context.Zoombox;
        private DrawCanvas Image => _context.DrawCanvas;

        public CvcieMouseMagnifierManager(
            EditorContext editorContext,
            Func<PoiMeasurementPoint, CancellationToken, ValueTask<CvcieProbeResult?>> calculatePoi,
            Func<bool> showDateFilePath,
            Func<int, int, (int pointIndex, int listIndex)> findNearbyPoints,
            Func<CvcieMouseProbeOptions> getOptions)
        {
            _context = editorContext;
            _mouseInfoProvider = editorContext.MouseInfoProvider;
            _updates = new CvcieProbeUpdates(editorContext.ImageView, calculatePoi, RenderSample);
            _showDateFilePath = showDateFilePath;
            _findNearbyPoints = findNearbyPoints;
            _getOptions = getOptions;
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
                    _mouseInfoProvider.PixelSampleChanged += HandlePixelSampleChanged;
                    Image.MouseEnter += MouseEnter;
                    Image.MouseLeave += MouseLeave;
                }
                else
                {
                    _updates.Reset();
                    _mouseInfoProvider.PixelSampleChanged -= HandlePixelSampleChanged;
                    Image.MouseEnter -= MouseEnter;
                    Image.MouseLeave -= MouseLeave;
                }
                OnPropertyChanged();
            }
        }
        private bool _isChecked;

        private void HandlePixelSampleChanged(object? sender, ImagePixelSample pixelSample)
        {
            if (IsChecked) _updates.Update(pixelSample, _getOptions().CreateMeasurementPoint(pixelSample.PixelX, pixelSample.PixelY));
        }

        public void MouseEnter(object sender, MouseEventArgs e) => DrawVisualImageControl(true);

        public void MouseLeave(object sender, MouseEventArgs e)
        {
            _updates.Reset();
            DrawVisualImageControl(false);
        }

        private void RenderSample(ImagePixelSample pixelSample, PoiMeasurementPoint point, CvcieProbeResult result)
        {
            (int channels, PoiMeasurementResult measurement) = result;
            if (channels == 1)
            {
                DrawProbeOverlay(pixelSample, $"Y:{measurement.Y:F4}", string.Empty, point);
            }
            else
            {
                DrawProbeOverlay(
                    pixelSample,
                    BuildPrimaryText(pixelSample, measurement.X, measurement.Y, measurement.Z),
                    $"x:{measurement.ChromaX:F4},y:{measurement.ChromaY:F4},u:{measurement.U:F2},v:{measurement.V:F2}",
                    point);
            }
        }

        private void DrawProbeOverlay(ImagePixelSample pixelSample, string text1, string text2, PoiMeasurementPoint point)
        {
            Point viewPosition = pixelSample.ViewPosition;

            if (Image.Source is not BitmapSource)
            {
                return;
            }

            using DrawingContext dc = DrawVisualImage.RenderOpen();

            if (point.Shape is PoiMeasurementShape.Circle or PoiMeasurementShape.Ellipse)
            {
                double radiusX = point.Width / 2.0;
                double radiusY = point.Shape == PoiMeasurementShape.Ellipse ? point.Height / 2.0 : radiusX;
                dc.DrawEllipse(Brushes.Transparent, new Pen(Brushes.Black, 2 / ZoomboxSub.ContentMatrix.M11), viewPosition, radiusX, radiusY);
                dc.DrawEllipse(Brushes.Transparent, new Pen(Brushes.White, 1 / ZoomboxSub.ContentMatrix.M11), viewPosition, radiusX, radiusY);
            }
            else if (point.Shape == PoiMeasurementShape.Rect)
            {
                double rectWidthValue = point.Width;
                double rectHeightValue = point.Height;
                dc.DrawRectangle(Brushes.Transparent, new Pen(Brushes.Black, 2 / ZoomboxSub.ContentMatrix.M11), new Rect(viewPosition.X - rectWidthValue / 2, viewPosition.Y - rectHeightValue / 2, rectWidthValue, rectHeightValue));
                dc.DrawRectangle(Brushes.Transparent, new Pen(Brushes.White, 1 / ZoomboxSub.ContentMatrix.M11), new Rect(viewPosition.X - rectWidthValue / 2, viewPosition.Y - rectHeightValue / 2, rectWidthValue, rectHeightValue));
            }

            var transform = new MatrixTransform(1 / ZoomboxSub.ContentMatrix.M11, ZoomboxSub.ContentMatrix.M12, ZoomboxSub.ContentMatrix.M21, 1 / ZoomboxSub.ContentMatrix.M22, (1 - 1 / ZoomboxSub.ContentMatrix.M11) * viewPosition.X, (1 - 1 / ZoomboxSub.ContentMatrix.M22) * viewPosition.Y);
            dc.PushTransform(transform);

            double x1 = viewPosition.X + 1;
            double y1 = viewPosition.Y + 26;
            double height = 0;

            Brush brush = Brushes.White;
            FontFamily fontFamily = new("Arial");
            double fontSize = 10;
            FormattedText formattedText = new(pixelSample.ValueText, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(fontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), fontSize, brush, VisualTreeHelper.GetDpi(DrawVisualImage).PixelsPerDip);
            FormattedText formattedTex1 = new(pixelSample.CoordinateText, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(fontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), fontSize, brush, VisualTreeHelper.GetDpi(DrawVisualImage).PixelsPerDip);
            FormattedText formattedTex4 = new(text1, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(fontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), fontSize, brush, VisualTreeHelper.GetDpi(DrawVisualImage).PixelsPerDip);
            FormattedText formattedTex5 = new(text2, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(fontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), fontSize, brush, VisualTreeHelper.GetDpi(DrawVisualImage).PixelsPerDip);
            double width = Math.Max(Math.Max(formattedText.Width, formattedTex1.Width), Math.Max(formattedTex4.Width, formattedTex5.Width)) + 10;

            dc.DrawRectangle(new SolidColorBrush((Color)ColorConverter.ConvertFromString("#AA000000")), new Pen(Brushes.White, 0), new Rect(x1 - 1, y1 + height + 1, width + 2, 60));

            dc.DrawText(formattedText, new Point(x1 + 5, y1 + height + 5));
            dc.DrawText(formattedTex1, new Point(x1 + 5, y1 + height + 18));
            dc.DrawText(formattedTex4, new Point(x1 + 5, y1 + height + 31));
            dc.DrawText(formattedTex5, new Point(x1 + 5, y1 + height + 44));

            dc.Pop();
            if (DrawVisualImage.Effect is not DropShadowEffect)
            {
                DrawVisualImage.Effect = new DropShadowEffect() { Opacity = 0.5 };
            }
        }

        private void DrawVisualImageControl(bool control)
        {
            if (control)
            {
                if (!Image.ContainsVisual(DrawVisualImage))
                {
                    Image.AddOverlayVisual(DrawVisualImage);
                }
            }
            else
            {
                if (Image.ContainsVisual(DrawVisualImage))
                {
                    Image.RemoveOverlayVisual(DrawVisualImage);
                }
            }
        }

        private string BuildPrimaryText(ImagePixelSample pixelSample, float dXVal, float dYVal, float dZVal)
        {
            string text = $"X:{dXVal:F1},Y:{dYVal:F1},Z:{dZVal:F1}";
            if (!_showDateFilePath())
            {
                return text;
            }

            (int pointIndex, int listIndex) = _findNearbyPoints(pixelSample.PixelX, pixelSample.PixelY);
            if (pointIndex < 0 || listIndex < 0)
            {
                return text;
            }

            return $"{text},({pointIndex + 1},{listIndex + 1})";
        }

        public void Dispose()
        {
            IsChecked = false;
            GC.SuppressFinalize(this);
        }
    }
}
