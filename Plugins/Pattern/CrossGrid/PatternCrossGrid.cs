using ColorVision.Common.MVVM;
using ColorVision.UI;
using OpenCvSharp;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;

namespace Pattern.CrossGrid
{
    /// <summary>
    /// 十字网格绘制模式
    /// </summary>
    public enum CrossGridDrawMode
    {
        /// <summary>
        /// 按数量绘制（指定线条数量，自动计算间隔）
        /// </summary>
        [Description("按数量")]
        ByCount,
        /// <summary>
        /// 按间隔绘制（指定间隔，自动计算线条数量）
        /// </summary>
        [Description("按间隔")]
        BySpacing
    }

    public class PatternCrossGridConfig:ViewModelBase,IConfig
    {
        [DisplayName("绘制模式")]
        public CrossGridDrawMode DrawMode { get => _DrawMode; set { _DrawMode = value; OnPropertyChanged(); } }
        private CrossGridDrawMode _DrawMode = CrossGridDrawMode.ByCount;

        // 按数量模式的参数
        [PropertyVisibility(nameof(DrawMode), CrossGridDrawMode.ByCount)]
        [DisplayName("水平线条数")]
        public int NumLinesHorizontal { get => _NumLinesHorizontal; set { _NumLinesHorizontal = value; OnPropertyChanged(); } }
        private int _NumLinesHorizontal = 5;

        [PropertyVisibility(nameof(DrawMode), CrossGridDrawMode.ByCount)]
        [DisplayName("垂直线条数")]
        public int NumLinesVertical { get => _NumLinesVertical; set { _NumLinesVertical = value; OnPropertyChanged(); } }
        private int _NumLinesVertical = 5;

        // 按间隔模式的参数
        [PropertyVisibility(nameof(DrawMode), CrossGridDrawMode.BySpacing)]
        [DisplayName("水平间隔")]
        public int SpacingHorizontal { get => _SpacingHorizontal; set { _SpacingHorizontal = value; OnPropertyChanged(); } }
        private int _SpacingHorizontal = 200;

        [PropertyVisibility(nameof(DrawMode), CrossGridDrawMode.BySpacing)]
        [DisplayName("垂直间隔")]
        public int SpacingVertical { get => _SpacingVertical; set { _SpacingVertical = value; OnPropertyChanged(); } }
        private int _SpacingVertical = 200;

        [DisplayName("水平线宽度")]
        public int HorizontalLineWidth { get => _HorizontalLineWidth; set { _HorizontalLineWidth = value; OnPropertyChanged(); } }
        private int _HorizontalLineWidth = 5;

        [DisplayName("垂直线宽度")]
        public int VerticalLineWidth { get => _VerticalLineWidth; set { _VerticalLineWidth = value; OnPropertyChanged(); } }
        private int _VerticalLineWidth = 5;


        [DisplayName("线条颜色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush LineBrush { get => _LineBrush; set { _LineBrush = value; OnPropertyChanged(); } }
        private SolidColorBrush _LineBrush = Brushes.White;

        [DisplayName("背景色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush BackgroundBrush { get => _BackgroundBrush; set { _BackgroundBrush = value; OnPropertyChanged(); } }
        private SolidColorBrush _BackgroundBrush = Brushes.Black;


        // 边缘线配置
        [DisplayName("绘制边缘线")]
        public bool AddEdgeLines { get => _AddEdgeLines; set { _AddEdgeLines = value; OnPropertyChanged(); } }
        private bool _AddEdgeLines;

        [PropertyVisibility(nameof(AddEdgeLines))]
        [DisplayName("边缘偏移量")]
        public int EdgeOffsetPx { get => _EdgeOffsetPx; set { _EdgeOffsetPx = value; OnPropertyChanged(); } }
        private int _EdgeOffsetPx = 200;

        [PropertyVisibility(nameof(AddEdgeLines))]
        [DisplayName("边缘线宽度")]
        public int EdgeThickness { get => _EdgeThickness; set { _EdgeThickness = value; OnPropertyChanged(); } }
        private int _EdgeThickness = 5;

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

    [DisplayName("十字网格")]
    public class PatternCrossGrid : IPatternBase<PatternCrossGridConfig>
    {
        public override UserControl GetPatternEditor() => new CrossGridEditor(Config); // 可自定义编辑器
        public override string GetTemplateName()
        {
            string baseName = "CrossGrid";
            if (Config.DrawMode == CrossGridDrawMode.ByCount)
            {
                baseName += $"_ByCount_{Config.NumLinesHorizontal}x{Config.NumLinesVertical}";
            }
            else
            {
                baseName += $"_BySpacing_{Config.SpacingHorizontal}x{Config.SpacingVertical}";
            }

            if (Config.AddEdgeLines)
            {
                baseName += $"_EdgeLines_{Config.EdgeOffsetPx}x{Config.EdgeThickness}";
            }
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
                    baseName += $"_View_{Config.FieldOfViewX:0.##}x{Config.FieldOfViewY:0.##}";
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

            Color background = Config.BackgroundBrush.Color;
            Color line = Config.LineBrush.Color;
            bool fullField = fovWidth == width && fovHeight == height;
            bool emptyField = fovWidth <= 0 || fovHeight <= 0;
            var area = new Rect((width - fovWidth) / 2, (height - fovHeight) / 2, fovWidth, fovHeight);

            // Keep the original Mat/ROI validation for empty or invalid fields.
            using Mat? empty = !fullField && emptyField
                ? new Mat(fovHeight, fovWidth, MatType.CV_8UC3, background.ToScalar())
                : null;
            var image = fullField && !emptyField
                ? new Mat(height, width, MatType.CV_8UC3)
                : new Mat(height, width, MatType.CV_8UC3, background.ToScalar());
            try
            {
                using Mat? field = fullField ? null : image[area];
                if (empty != null)
                    empty.CopyTo(field!);
                else if (!emptyField)
                    FillGrid(field ?? image, fovWidth, fovHeight, background, line);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private void FillGrid(Mat field, int width, int height, Color background, Color line)
        {
            bool[] horizontalRows = new bool[height], verticalColumns = new bool[width];
            if (Config.DrawMode == CrossGridDrawMode.ByCount)
            {
                MarkLinesByCount(horizontalRows, Config.NumLinesHorizontal, Config.HorizontalLineWidth);
                MarkLinesByCount(verticalColumns, Config.NumLinesVertical, Config.VerticalLineWidth);
            }
            else
            {
                MarkLinesBySpacing(horizontalRows, Config.SpacingHorizontal, Config.HorizontalLineWidth);
                MarkLinesBySpacing(verticalColumns, Config.SpacingVertical, Config.VerticalLineWidth);
            }

            if (Config.AddEdgeLines)
            {
                MarkEdgeLines(horizontalRows, Config.EdgeOffsetPx, Config.EdgeThickness);
                MarkEdgeLines(verticalColumns, Config.EdgeOffsetPx, Config.EdgeThickness);
            }

            var backgroundPixel = new Vec3b(background.B, background.G, background.R);
            var linePixel = new Vec3b(line.B, line.G, line.R);
            Span<Vec3b> verticalRow = new Vec3b[width];
            for (int x = 0; x < width; x++)
                verticalRow[x] = verticalColumns[x] ? linePixel : backgroundPixel;

            var destination = field.AsRows<Vec3b>();
            for (int y = 0; y < height; y++)
            {
                Span<Vec3b> row = destination[y];
                if (horizontalRows[y])
                    row.Fill(linePixel);
                else
                    verticalRow.CopyTo(row);
            }
            GC.KeepAlive(field);
        }

        private static void MarkLinesByCount(Span<bool> coverage, int count, int thickness)
        {
            if (count <= 0 || thickness <= 0 || thickness / 2 >= coverage.Length)
                return;

            // Dense grids visit every integer center. Mark their union without iterating duplicate centers.
            if (count >= coverage.Length)
            {
                coverage.Fill(true);
                return;
            }
            for (int index = 0; index < count; index++)
            {
                int center = (int)(((index + 1L) * coverage.Length) / (count + 1L));
                MarkLine(coverage, center, thickness);
            }
        }

        private static void MarkLinesBySpacing(Span<bool> coverage, int spacing, int thickness)
        {
            if (spacing <= 0 || thickness <= 0)
                return;

            int center = coverage.Length / 2;
            MarkLine(coverage, center, thickness);
            for (int offset = spacing; offset < center; offset += spacing)
            {
                MarkLine(coverage, center - offset, thickness);
                MarkLine(coverage, center + offset, thickness);
            }
        }

        private static void MarkEdgeLines(Span<bool> coverage, int offset, int thickness)
        {
            if (offset <= 0 || offset >= coverage.Length || thickness <= 0)
                return;

            MarkLine(coverage, offset, thickness);
            MarkLine(coverage, coverage.Length - offset, thickness);
        }

        private static void MarkLine(Span<bool> coverage, int center, int thickness)
        {
            int start = center - thickness / 2;
            // A line starting beyond the near edge is skipped. Only its far edge is clipped.
            if ((uint)start < (uint)coverage.Length)
                coverage.Slice(start, Math.Min(thickness, coverage.Length - start)).Fill(true);
        }
    }
}
