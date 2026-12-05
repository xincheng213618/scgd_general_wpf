using ColorVision.Common.MVVM;
using ColorVision.UI;
using Newtonsoft.Json;
using OpenCvSharp;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;

namespace Pattern.LinePairMTF
{
    public enum ChartType
    {
        FourLinePair,
        RotatedRect, // 斜方块
        BMW           // 宝马图
    }


    public class PatternLinePairMTFConfig : ViewModelBase, IConfig
    {
        [DisplayName("线条颜色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush LineBrush { get => _LineBrush; set { _LineBrush = value; OnPropertyChanged(); OnPropertyChanged(nameof(LineBrushTag)); } }
        private SolidColorBrush _LineBrush = Brushes.Black;

        [DisplayName("背景色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush BackgroundBrush { get => _BackgroundBrush; set { _BackgroundBrush = value; OnPropertyChanged(); OnPropertyChanged(nameof(BackgroundBrushTag)); } }
        private SolidColorBrush _BackgroundBrush = Brushes.Green;

        [DisplayName("图像类型")]
        public ChartType ChartType { get => _ChartType; set { _ChartType = value; OnPropertyChanged(); } }
        private ChartType _ChartType = ChartType.FourLinePair;

        public int LineThickness { get => _LineThickness; set { _LineThickness = value; OnPropertyChanged(); } }
        private int _LineThickness = 2;

        public int LineLength { get => _LineLength; set { _LineLength = value; OnPropertyChanged(); } }
        private int _LineLength = 40;
        public double Angle { get => _Angle; set { _Angle = value; OnPropertyChanged(); } }
        private double _Angle = 45.0; // 默认45度

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public List<double> FieldX { get => _FieldX; set{ _FieldX = value; OnPropertyChanged(); } }
        private List<double> _FieldX = new List<double> { 0, 0.5, 0.8 };


        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public List<double> FieldY { get => _FieldY; set { _FieldY = value; OnPropertyChanged(); } }
        private List<double> _FieldY = new List<double> { 0, 0.5, 0.8 };


        [Browsable(false)]
        public string LineBrushTag => LineBrush.ToColorTag();
        
        [Browsable(false)]
        public string BackgroundBrushTag => BackgroundBrush.ToColorTag();

        [DisplayName("尺寸模式")]
        public PatternSizeMode SizeMode { get => _SizeMode; set { _SizeMode = value; OnPropertyChanged(); } }
        private PatternSizeMode _SizeMode = PatternSizeMode.ByFieldOfView;

        [PropertyVisibility(nameof(SizeMode), PatternSizeMode.ByFieldOfView)]
        [DisplayName("视场系数X")]
        public double FieldOfViewX { get => _FieldOfViewX; set { _FieldOfViewX = value; OnPropertyChanged(); } }
        private double _FieldOfViewX = 1.0;

        [PropertyVisibility(nameof(SizeMode), PatternSizeMode.ByFieldOfView)]
        [DisplayName("视场系数Y")]
        public double FieldOfViewY { get => _FieldOfViewY; set { _FieldOfViewY = value; OnPropertyChanged(); } }
        private double _FieldOfViewY = 1.0;

        [PropertyVisibility(nameof(SizeMode), PatternSizeMode.ByPixelSize)]
        [DisplayName("像素宽度")]
        public int PixelWidth { get => _PixelWidth; set { _PixelWidth = value; OnPropertyChanged(); } }
        private int _PixelWidth = 100;
        [PropertyVisibility(nameof(SizeMode), PatternSizeMode.ByPixelSize)]
        [DisplayName("像素高度")]
        public int PixelHeight { get => _PixelHeight; set { _PixelHeight = value; OnPropertyChanged(); } }
        private int _PixelHeight = 100;


    }

    [DisplayName("MTF")]
    public class PatternLinePairMTF : IPatternBase<PatternLinePairMTFConfig>
    {
        public override UserControl GetPatternEditor() => new LinePairMTFEditor(Config);

        public override string GetTemplateName()
        {
            string baseName = Config.ChartType.ToString() + "_" + Config.LineBrushTag + Config.BackgroundBrushTag +
                $"_{Config.LineThickness}_{Config.LineLength}";
            
            // Add FOV/Pixel suffix
            if (Config.SizeMode == PatternSizeMode.ByPixelSize)
            {
                baseName += $"_Pixel_{Config.PixelWidth}x{Config.PixelHeight}";
            }
            else // ByFieldOfView
            {
                // Only add suffix if not full FOV
                if (Config.FieldOfViewX != 1.0 || Config.FieldOfViewY != 1.0)
                {
                    baseName += $"_FOV_{Config.FieldOfViewX:0.##}x{Config.FieldOfViewY:0.##}";
                }
            }
            
            return baseName;
        }

        public override Mat Gen(int height, int width)
        {
            int fovWidth, fovHeight;

            // Calculate dimensions based on size mode
            if (Config.SizeMode == PatternSizeMode.ByPixelSize)
            {
                // Use pixel-based dimensions
                fovWidth = Math.Min(Config.PixelWidth, width);
                fovHeight = Math.Min(Config.PixelHeight, height);
            }
            else // ByFieldOfView
            {
                // Use field-of-view coefficients
                double fovx = Math.Max(0, Math.Min(Config.FieldOfViewX, 1.0));
                double fovy = Math.Max(0, Math.Min(Config.FieldOfViewY, 1.0));

                fovWidth = (int)(width * fovx);
                fovHeight = (int)(height * fovy);
            }

            // If dimensions match the entire image, generate pattern directly
            if (fovWidth == width && fovHeight == height)
            {
                Mat checker = new Mat(fovHeight, fovWidth, MatType.CV_8UC3, Config.BackgroundBrush.ToScalar());

            int cent_x = fovWidth / 2;
            int cent_y = fovHeight / 2;

            var fieldX = Config.FieldX;
            var fieldY = Config.FieldY;
            int count = Math.Min(fieldX.Count, fieldY.Count);

            for (int i = 0; i < count; i++)
            {
                double fx = fieldX[i];
                double fy = fieldY[i];

                int x1 = (int)(cent_x - cent_x * fx);
                int y1 = (int)(cent_y - cent_y * fy);
                int x2 = (int)(cent_x + cent_x * fx);
                int y2 = (int)(cent_y - cent_y * fy);
                int x3 = (int)(cent_x - cent_x * fx);
                int y3 = (int)(cent_y + cent_y * fy);
                int x4 = (int)(cent_x + cent_x * fx);
                int y4 = (int)(cent_y + cent_y * fy);
                if (Config.ChartType == ChartType.FourLinePair)
                {
                    DrawFourLinePair(checker, fovWidth, fovHeight, Config.LineLength, Config.LineThickness, Config.LineBrush.ToScalar(), x1, y1);

                    DrawFourLinePair(checker, fovWidth, fovHeight, Config.LineLength, Config.LineThickness, Config.LineBrush.ToScalar(), x2, y2);

                    DrawFourLinePair(checker, fovWidth, fovHeight, Config.LineLength, Config.LineThickness, Config.LineBrush.ToScalar(), x3, y3);

                    DrawFourLinePair(checker, fovWidth, fovHeight, Config.LineLength, Config.LineThickness, Config.LineBrush.ToScalar(), x4, y4);

                }
                else if (Config.ChartType == ChartType.RotatedRect)
                {
                    // 以RotatedRect为例
                    DrawRotatedRect(checker, x1, y1, Config.LineLength, Config.LineThickness, Config.Angle, Config.LineBrush.ToScalar());
                    DrawRotatedRect(checker, x2, y2, Config.LineLength, Config.LineThickness, Config.Angle, Config.LineBrush.ToScalar());
                    DrawRotatedRect(checker, x3, y3, Config.LineLength, Config.LineThickness, Config.Angle, Config.LineBrush.ToScalar());
                    DrawRotatedRect(checker, x4, y4, Config.LineLength, Config.LineThickness, Config.Angle, Config.LineBrush.ToScalar());
                }
                else if (Config.ChartType == ChartType.BMW)
                {
                    DrawBMW(checker, x1, y1, Config.LineLength, Config.Angle, Config.LineBrush.ToScalar());
                    DrawBMW(checker, x2, y2, Config.LineLength, Config.Angle, Config.LineBrush.ToScalar());
                    DrawBMW(checker, x3, y3, Config.LineLength, Config.Angle, Config.LineBrush.ToScalar());
                    DrawBMW(checker, x4, y4, Config.LineLength, Config.Angle, Config.LineBrush.ToScalar());
                }
            }

            return checker;
        }
        else
        {
            // Create background mat
            var mat = new Mat(height, width, MatType.CV_8UC3, Config.BackgroundBrush.ToScalar());
            int startX = (width - fovWidth) / 2;
            int startY = (height - fovHeight) / 2;

            Mat checker = new Mat(fovHeight, fovWidth, MatType.CV_8UC3, Config.BackgroundBrush.ToScalar());

            int cent_x = fovWidth / 2;
            int cent_y = fovHeight / 2;

            var fieldX = Config.FieldX;
            var fieldY = Config.FieldY;
            int count = Math.Min(fieldX.Count, fieldY.Count);

            for (int i = 0; i < count; i++)
            {
                double fx = fieldX[i];
                double fy = fieldY[i];

                int x1 = (int)(cent_x - cent_x * fx);
                int y1 = (int)(cent_y - cent_y * fy);
                int x2 = (int)(cent_x + cent_x * fx);
                int y2 = (int)(cent_y - cent_y * fy);
                int x3 = (int)(cent_x - cent_x * fx);
                int y3 = (int)(cent_y + cent_y * fy);
                int x4 = (int)(cent_x + cent_x * fx);
                int y4 = (int)(cent_y + cent_y * fy);
                if (Config.ChartType == ChartType.FourLinePair)
                {
                    DrawFourLinePair(checker, fovWidth, fovHeight, Config.LineLength, Config.LineThickness, Config.LineBrush.ToScalar(), x1, y1);

                    DrawFourLinePair(checker, fovWidth, fovHeight, Config.LineLength, Config.LineThickness, Config.LineBrush.ToScalar(), x2, y2);

                    DrawFourLinePair(checker, fovWidth, fovHeight, Config.LineLength, Config.LineThickness, Config.LineBrush.ToScalar(), x3, y3);

                    DrawFourLinePair(checker, fovWidth, fovHeight, Config.LineLength, Config.LineThickness, Config.LineBrush.ToScalar(), x4, y4);

                }
                else if (Config.ChartType == ChartType.RotatedRect)
                {
                    // 以RotatedRect为例
                    DrawRotatedRect(checker, x1, y1, Config.LineLength, Config.LineThickness, Config.Angle, Config.LineBrush.ToScalar());
                    DrawRotatedRect(checker, x2, y2, Config.LineLength, Config.LineThickness, Config.Angle, Config.LineBrush.ToScalar());
                    DrawRotatedRect(checker, x3, y3, Config.LineLength, Config.LineThickness, Config.Angle, Config.LineBrush.ToScalar());
                    DrawRotatedRect(checker, x4, y4, Config.LineLength, Config.LineThickness, Config.Angle, Config.LineBrush.ToScalar());
                }
                else if (Config.ChartType == ChartType.BMW)
                {
                    DrawBMW(checker, x1, y1, Config.LineLength, Config.Angle, Config.LineBrush.ToScalar());
                    DrawBMW(checker, x2, y2, Config.LineLength, Config.Angle, Config.LineBrush.ToScalar());
                    DrawBMW(checker, x3, y3, Config.LineLength, Config.Angle, Config.LineBrush.ToScalar());
                    DrawBMW(checker, x4, y4, Config.LineLength, Config.Angle, Config.LineBrush.ToScalar());
                }
            }
            // 4. 贴到底图中心
            checker.CopyTo(mat[new Rect(startX, startY, fovWidth, fovHeight)]);
            checker.Dispose();
            return mat;
        }
        }

        // 斜方块
        private static void DrawRotatedRect(Mat mat, int cx, int cy, int size, int thickness, double angle, Scalar color)
        {
            var rect = new RotatedRect(new Point2f(cx, cy), new Size2f(size, size), (float)angle);
            Point2f[] vertices = rect.Points();
            Point[] pts = Array.ConvertAll(vertices, v => new Point((int)v.X, (int)v.Y));
            Cv2.FillConvexPoly(mat, pts, color);
        }

        // 宝马图
        private static void DrawBMW(Mat mat, int cx, int cy, int size, double angle, Scalar color)
        {
            // 画两个对称的扇形
            Cv2.Ellipse(mat, new Point(cx, cy), new Size(size, size), angle, 0, 90, color, -1, LineTypes.AntiAlias);
            Cv2.Ellipse(mat, new Point(cx, cy), new Size(size, size), angle, 180, 270, color, -1, LineTypes.AntiAlias);
        }

        // Draw the filled bands of each quadrant in the original phase.
        private static void DrawFourLinePair(Mat mat, int width, int height, int lineLength, int lineThickness, Scalar lineColor, int xpoint, int ypoint)
        {
            if (lineLength <= 0)
                return;
            if (lineThickness == 0)
                throw new DivideByZeroException();

            long bandWidth = Math.Abs((long)lineThickness);
            long period = 2 * bandWidth;
            long left = unchecked(xpoint - lineLength);
            long top = unchecked(ypoint - lineLength);
            // Keep the interleaved draw order when a full scan costs at most one viewport axis plus a period.
            if (lineLength > Math.Max(width, height) + period)
            {
                DrawVisibleBands(top, left, horizontal: true);
                DrawVisibleBands(ypoint, xpoint, horizontal: true);
                DrawVisibleBands(xpoint, top, horizontal: false);
                DrawVisibleBands(left, ypoint, horizontal: false);
                return;
            }

            for (long offset = 0; offset < lineLength; offset += period)
            {
                long visibleBandWidth = Math.Min(bandWidth, lineLength - offset);
                FillClippedRectangle(left, top + offset, lineLength, visibleBandWidth);
                FillClippedRectangle(xpoint, ypoint + offset, lineLength, visibleBandWidth);
                FillClippedRectangle(xpoint + offset, top, visibleBandWidth, lineLength);
                FillClippedRectangle(left + offset, ypoint, visibleBandWidth, lineLength);
            }

            void FillClippedRectangle(long x, long y, long rectWidth, long rectHeight)
            {
                int x1 = (int)Math.Clamp(x, 0, width);
                int y1 = (int)Math.Clamp(y, 0, height);
                int x2 = (int)Math.Clamp(x + rectWidth, 0, width);
                int y2 = (int)Math.Clamp(y + rectHeight, 0, height);
                if (x2 > x1 && y2 > y1)
                    Cv2.Rectangle(mat, new Rect(x1, y1, x2 - x1, y2 - y1), lineColor, -1, LineTypes.Link8);
            }

            void DrawVisibleBands(long phaseOrigin, long strokeOrigin, bool horizontal)
            {
                int phaseLimit = horizontal ? height : width;
                int strokeLimit = horizontal ? width : height;
                int strokeStart = (int)Math.Clamp(strokeOrigin, 0, strokeLimit);
                int strokeEnd = (int)Math.Clamp(strokeOrigin + lineLength, 0, strokeLimit);
                if (strokeEnd <= strokeStart)
                    return;

                long visibleStart = Math.Max(0, -phaseOrigin);
                long visibleEnd = Math.Min(lineLength, phaseLimit - phaseOrigin);
                if (visibleEnd <= visibleStart)
                    return;

                // Align with the original period so clipping does not restart the pattern.
                long firstBand = visibleStart / period * period;
                for (long band = firstBand; band < visibleEnd; band += period)
                {
                    long start = Math.Max(band, visibleStart);
                    long end = Math.Min(band + bandWidth, visibleEnd);
                    if (end <= start)
                        continue;

                    int phaseStart = (int)(phaseOrigin + start);
                    int bandSize = (int)(end - start);
                    int strokeSize = strokeEnd - strokeStart;
                    Rect stripe = horizontal
                        ? new Rect(strokeStart, phaseStart, strokeSize, bandSize)
                        : new Rect(phaseStart, strokeStart, bandSize, strokeSize);
                    Cv2.Rectangle(mat, stripe, lineColor, -1, LineTypes.Link8);
                }
            }
        }
    }

}
