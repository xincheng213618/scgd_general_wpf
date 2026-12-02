using ColorVision.Common.MVVM;
using ColorVision.UI;
using OpenCvSharp;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;

namespace Pattern.Checkerboard
{
    public enum CheckerboardSizeMode
    {
        ByGridCount,
        ByCellSize
    }


    public class PatternCheckerboardConfig:ViewModelBase,IConfig
    {


        [DisplayName("主色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush MainBrush { get => _MainBrush; set { _MainBrush = value; OnPropertyChanged(); OnPropertyChanged(nameof(MainBrushTag)); } }
        private SolidColorBrush _MainBrush = Brushes.White;

        [DisplayName("副色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush AltBrush { get => _AltBrush; set { _AltBrush = value; OnPropertyChanged(); OnPropertyChanged(nameof(AltBrushTag)); } }
        private SolidColorBrush _AltBrush = Brushes.Black;

        [PropertyVisibility(nameof(CheckerboardSizeMode), CheckerboardSizeMode.ByGridCount)]
        public int GridX { get => _GridX; set { _GridX = value; OnPropertyChanged(); } }
        private int _GridX = 8;
        [PropertyVisibility(nameof(CheckerboardSizeMode), CheckerboardSizeMode.ByGridCount)]
        public int GridY { get => _GridY; set { _GridY = value; OnPropertyChanged(); } }
        private int _GridY = 8;

        [PropertyVisibility(nameof(CheckerboardSizeMode), CheckerboardSizeMode.ByCellSize)]
        public int CellW { get => _CellW; set { _CellW = value; OnPropertyChanged(); } }
        private int _CellW = 32;

        [PropertyVisibility(nameof(CheckerboardSizeMode), CheckerboardSizeMode.ByCellSize)]
        public int CellH { get => _CellH; set { _CellH = value; OnPropertyChanged(); } }
        private int _CellH = 32;

        [DisplayName("绘制模式")]
        public CheckerboardSizeMode CheckerboardSizeMode { get => _CheckerboardSizeMode; set { _CheckerboardSizeMode = value; OnPropertyChanged(); } }
        private CheckerboardSizeMode _CheckerboardSizeMode = CheckerboardSizeMode.ByGridCount;

        [Browsable(false)]
        public string MainBrushTag => MainBrush.ToColorTag();
        
        [Browsable(false)]
        public string AltBrushTag => AltBrush.ToColorTag();

        [DisplayName("视场背景")]
        public SolidColorBrush BackGroundBrush { get => _BackGroundBrush; set { _BackGroundBrush = value; OnPropertyChanged(); } }
        private SolidColorBrush _BackGroundBrush = Brushes.Black;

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

    [DisplayName("棋盘格")]
    public class PatternCheckerboard : IPatternBase<PatternCheckerboardConfig>
    {
        public override UserControl GetPatternEditor() => new CheckerboardEditor(Config);
        public override string GetTemplateName()
        {
            string str = string.Empty;
            if (Config.CheckerboardSizeMode == CheckerboardSizeMode.ByGridCount)
            {
                str = $"{Config.GridX}x{Config.GridY}";
            }
            else 
            {
                str = $"{Config.CellW}x{Config.CellH}";
            }
            string baseName = "Checkerboard" + "_" + Config.MainBrushTag + Config.AltBrushTag + "_" + str;
            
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

            bool fullField = fovWidth == width && fovHeight == height;
            var area = new Rect((width - fovWidth) / 2, (height - fovHeight) / 2, fovWidth, fovHeight);
            if (fovWidth <= 0 || fovHeight <= 0)
                return CreateEmptyField(height, width, area, fullField);

            double gridX, gridY, cellW, cellH;
            if (Config.CheckerboardSizeMode == CheckerboardSizeMode.ByGridCount)
            {
                gridX = Config.GridX;
                gridY = Config.GridY;
                cellW = (double)fovWidth / gridX;
                cellH = (double)fovHeight / gridY;
            }
            else // ByCellSize
            {
                cellW = Config.CellW;
                cellH = Config.CellH;
                if (cellW == 0) throw new ArgumentOutOfRangeException(nameof(Config.CellW));
                if (cellH == 0) throw new ArgumentOutOfRangeException(nameof(Config.CellH));
                gridX = Math.Max(1, fovWidth / cellW);
                gridY = Math.Max(1, fovHeight / cellH);
            }

            var image = fullField ? new Mat(height, width, MatType.CV_8UC3)
                : new Mat(height, width, MatType.CV_8UC3, Config.BackGroundBrush.ToScalar());
            try
            {
                using var field = fullField ? null : image[area];
                DrawRows(field ?? image, fovWidth, fovHeight, gridX, gridY, cellW, cellH);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private void DrawRows(Mat field, int width, int height, double columns, double rows, double cellWidth, double cellHeight)
        {
            Color main = Config.MainBrush.Color, alternate = Config.AltBrush.Color;
            var mainPixel = new Vec3b(main.B, main.G, main.R);
            var alternatePixel = new Vec3b(alternate.B, alternate.G, alternate.R);
            byte[] xCoverage = GetParityCoverage(width, columns, cellWidth);
            byte[] yCoverage = GetParityCoverage(height, rows, cellHeight);

            // Adjacent cells can overlap where fractional starts are floored and extents are rounded up.
            // A pixel is alternate whenever any covering row/column pair has opposite parity.
            Vec3b[] evenRow = new Vec3b[width], oddRow = new Vec3b[width], overlapRow = new Vec3b[width];
            for (int x = 0; x < width; x++)
            {
                byte coverage = xCoverage[x];
                evenRow[x] = (coverage & 2) != 0 ? alternatePixel : mainPixel;
                oddRow[x] = (coverage & 1) != 0 ? alternatePixel : mainPixel;
                overlapRow[x] = coverage != 0 ? alternatePixel : mainPixel;
            }

            var destination = field.AsRows<Vec3b>();
            for (int y = 0; y < height; y++)
            {
                Span<Vec3b> row = destination[y];
                switch (yCoverage[y])
                {
                    case 1: evenRow.AsSpan().CopyTo(row); break;
                    case 2: oddRow.AsSpan().CopyTo(row); break;
                    case 3: overlapRow.AsSpan().CopyTo(row); break;
                    default: row.Fill(mainPixel); break;
                }
            }
            GC.KeepAlive(field);
        }

        private static byte[] GetParityCoverage(int length, double count, double size)
        {
            byte[] coverage = new byte[length];
            for (int index = 0; index < count; index++)
            {
                double position = index * size;
                double extent = index == count - 1 ? length - position : size;
                int start = (int)position;
                int end = (int)Math.Min(length, start + (long)Math.Ceiling(extent));
                byte parity = (byte)(1 << (index & 1));
                for (int pixel = start; pixel < end; pixel++)
                    coverage[pixel] |= parity;
            }
            return coverage;
        }

        private Mat CreateEmptyField(int height, int width, Rect area, bool fullField)
        {
            var empty = new Mat(area.Height, area.Width, MatType.CV_8UC3, Config.MainBrush.ToScalar());
            if (fullField)
                return empty;

            using (empty)
            {
                var image = new Mat(height, width, MatType.CV_8UC3, Config.BackGroundBrush.ToScalar());
                try
                {
                    using var field = image[area];
                    empty.CopyTo(field);
                    return image;
                }
                catch
                {
                    image.Dispose();
                    throw;
                }
            }
        }
    }
}
