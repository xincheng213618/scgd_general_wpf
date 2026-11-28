using ColorVision.Common.MVVM;
using ColorVision.UI;
using OpenCvSharp;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;

namespace Pattern.NineDot
{
    // 新增枚举
    public enum DotFitType
    {
        Center,         // 居中原样
        Inscribed,      // 内切
        Circumscribed   // 外切
    }


    public class PatternNineDotConfig:ViewModelBase,IConfig
    {
        [DisplayName("主色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush MainBrush { get => _MainBrush; set { _MainBrush = value; OnPropertyChanged(); OnPropertyChanged(nameof(MainBrushTag)); } }
        private SolidColorBrush _MainBrush = Brushes.Black;

        [DisplayName("副色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush AltBrush { get => _AltBrush; set { _AltBrush = value; OnPropertyChanged(); OnPropertyChanged(nameof(AltBrushTag)); } }
        private SolidColorBrush _AltBrush = Brushes.White;

        public int Radius { get => _Radius; set { _Radius = value; OnPropertyChanged(); } }
        private int _Radius = 30;

        public int Cols { get => _Cols; set { _Cols = value; OnPropertyChanged(); } }
        private int _Cols =3;

        public int Rows { get => _Rows; set { _Rows = value; OnPropertyChanged(); } }
        private int _Rows = 3;
        public DotFitType DotFitType { get => _DotFitType; set { _DotFitType = value; OnPropertyChanged(); } }
        private DotFitType _DotFitType = DotFitType.Center;

        /// <summary>
        /// 是否使用矩形（为 false 时使用圆形）
        /// </summary>
        public bool UseRectangle { get => _UseRectangle; set { _UseRectangle = value; OnPropertyChanged(); } }
        private bool _UseRectangle;

        /// <summary>
        /// 矩形宽度（像素）
        /// </summary>
        public int RectWidth { get => _RectWidth; set { _RectWidth = value; OnPropertyChanged(); } }
        private int _RectWidth = 6;

        /// <summary>
        /// 矩形高度（像素）
        /// </summary>
        public int RectHeight { get => _RectHeight; set { _RectHeight = value; OnPropertyChanged(); } }
        private int _RectHeight = 6;


        public double MarginRatioX
        {
            get => _MarginRatioX;
            set { _MarginRatioX = value; OnPropertyChanged(); }
        }
        private double _MarginRatioX = 0.1;

        public double MarginRatioY
        {
            get => _MarginRatioY;
            set { _MarginRatioY = value; OnPropertyChanged(); }
        }
        private double _MarginRatioY = 0.1;

        [Browsable(false)]
        public string MainBrushTag => MainBrush.ToColorTag();
        
        [Browsable(false)]
        public string AltBrushTag => AltBrush.ToColorTag();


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

    [DisplayName("九点")]
    public class PatternNineDot : IPatternBase<PatternNineDotConfig>
    {
        public override UserControl GetPatternEditor() => new NineDotEditor(Config);
        public override string GetTemplateName()
        {
            string shape = !Config.UseRectangle
                ? $"Circle_{Config.Radius}"
                : $"Rect_{Config.RectWidth}x{Config.RectHeight}";
            string baseName = $"Distortion_{Config.MainBrushTag}{Config.AltBrushTag}_{Config.Rows}x{Config.Cols}_{shape}";
            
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
        public static List<Point> GetBilinearGridPoints(List<Point> quad, int rows, int cols)
        {
            var result = new List<Point>();
            VisitGridPoints(quad, rows, cols, result.Add);
            return result;
        }

        private static void VisitGridPoints(List<Point> quad, int rows, int cols, Action<Point> visit)
        {
            if (rows <= 0 || cols <= 0)
                return;

            Point topLeft = quad[0];
            Point topRight = quad[1];
            Point bottomRight = quad[2];
            Point bottomLeft = quad[3];
            double rowStep = rows > 1 ? 1.0 / (rows - 1) : 0;
            double colStep = cols > 1 ? 1.0 / (cols - 1) : 0;
            for (int i = 0; i < rows; i++)
            {
                double u = i * rowStep;
                for (int j = 0; j < cols; j++)
                {
                    double v = j * colStep;
                    double topLeftWeight = (1 - u) * (1 - v);
                    double topRightWeight = (1 - u) * v;
                    double bottomRightWeight = u * v;
                    double bottomLeftWeight = u * (1 - v);
                    double x = topLeftWeight * topLeft.X + topRightWeight * topRight.X + bottomRightWeight * bottomRight.X + bottomLeftWeight * bottomLeft.X;
                    double y = topLeftWeight * topLeft.Y + topRightWeight * topRight.Y + bottomRightWeight * bottomRight.Y + bottomLeftWeight * bottomLeft.Y;

                    visit(new Point(Math.Round(x), Math.Round(y)));
                }
            }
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

            Scalar background = Config.MainBrush.ToScalar();
            if (fovWidth == width && fovHeight == height)
                return DrawInto(new Mat(height, width, MatType.CV_8UC3, background), null);

            var area = new Rect((width - fovWidth) / 2, (height - fovHeight) / 2, fovWidth, fovHeight);
            if (fovWidth > 0 && fovHeight > 0)
                return DrawInto(new Mat(height, width, MatType.CV_8UC3, background), area);

            // Preserve the original drawing and ROI validation for nonpositive field extents.
            using Mat emptyField = DrawInto(new Mat(fovHeight, fovWidth, MatType.CV_8UC3, background), null);
            var image = new Mat(height, width, MatType.CV_8UC3, background);
            try
            {
                using Mat target = image[area];
                emptyField.CopyTo(target);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private Mat DrawInto(Mat image, Rect? area)
        {
            try
            {
                using Mat? field = area is Rect region ? image[region] : null;
                DrawGrid(field ?? image);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private void DrawGrid(Mat ninedot)
        {
            int fovWidth = ninedot.Width;
            int fovHeight = ninedot.Height;
            Scalar color = Config.AltBrush.ToScalar();
            int rectW = Config.RectWidth;
            int rectH = Config.RectHeight;

            // 支持比例和绝对值
            double marginX = Config.MarginRatioX < 1 ? fovWidth * Config.MarginRatioX : Config.MarginRatioX;
            double marginY = Config.MarginRatioY < 1 ? fovHeight * Config.MarginRatioY : Config.MarginRatioY;

            List<Point> quad;
            if (Config.DotFitType == DotFitType.Center)
            {
                quad = new List<Point>
        {
            new Point(marginX, marginY),
            new Point(fovWidth - marginX, marginY),
            new Point(fovWidth - marginX, fovHeight - marginY),
            new Point(marginX, fovHeight - marginY)
        };
            }
            else
            {
                double offsetX = Config.UseRectangle ? rectW / 2.0 : Config.Radius;
                double offsetY = Config.UseRectangle ? rectH / 2.0 : Config.Radius;
                if (Config.DotFitType == DotFitType.Inscribed)
                {
                    quad = new List<Point>
            {
                new Point(marginX + offsetX, marginY + offsetY),
                new Point(fovWidth - marginX - offsetX, marginY + offsetY),
                new Point(fovWidth - marginX - offsetX, fovHeight - marginY - offsetY),
                new Point(marginX + offsetX, fovHeight - marginY - offsetY)
            };
                }
                else // Circumscribed
                {
                    quad = new List<Point>
            {
                new Point(marginX - offsetX, marginY - offsetY),
                new Point(fovWidth - marginX + offsetX, marginY - offsetY),
                new Point(fovWidth - marginX + offsetX, fovHeight - marginY + offsetY),
                new Point(marginX - offsetX, fovHeight - marginY + offsetY)
            };
                }
            }

            if (Config.UseRectangle)
            {
                VisitGridPoints(quad, Config.Rows, Config.Cols, point =>
                    Cv2.Rectangle(ninedot, new Rect(point.X - rectW / 2, point.Y - rectH / 2, rectW, rectH), color, -1));
            }
            else
            {
                int radius = Config.Radius;
                VisitGridPoints(quad, Config.Rows, Config.Cols, point => Cv2.Circle(ninedot, point, radius, color, -1));
            }
        }
    }
}
