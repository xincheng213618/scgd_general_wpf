using ColorVision.Common.MVVM;
using ColorVision.UI;
using OpenCvSharp;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;

namespace Pattern.Stripe
{

    public enum StripeMode
    {
        Horizontal,
        Vertical
    }

    public class PatternStripeConfig:ViewModelBase,IConfig
    {
        [DisplayName("主色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush MainBrush { get => _MainBrush; set { _MainBrush = value; OnPropertyChanged(); OnPropertyChanged(nameof(MainBrushTag)); } }
        private SolidColorBrush _MainBrush = Brushes.Black;
        [Browsable(false)]
        public string MainBrushTag => MainBrush.ToColorTag();

        [DisplayName("副色"), PropertyEditorType(typeof(PatternBrushPropertiesEditor))]
        public SolidColorBrush AltBrush { get => _AltBrush; set { _AltBrush = value; OnPropertyChanged(); OnPropertyChanged(nameof(AltBrushTag)); } }
        private SolidColorBrush _AltBrush = Brushes.White;
        [Browsable(false)]
        public string AltBrushTag => AltBrush.ToColorTag();


        public StripeMode StripeMode { get => _StripeMode; set { _StripeMode = value; OnPropertyChanged(); } }
        private StripeMode _StripeMode = StripeMode.Horizontal;

        [PropertyVisibility(nameof(StripeMode), StripeMode.Horizontal)]
        public int HorizontalSpacing { get => _HorizontalSpacing; set { _HorizontalSpacing = value; OnPropertyChanged(); } }
        private int _HorizontalSpacing = 2;
        [PropertyVisibility(nameof(StripeMode), StripeMode.Horizontal)]
        public int HorizontalWidth { get => _HorizontalWidth; set { _HorizontalWidth = value; OnPropertyChanged(); } }
        private int _HorizontalWidth = 1;

        [PropertyVisibility(nameof(StripeMode), StripeMode.Vertical)]
        public int VerticalSpacing { get => _VerticalSpacing; set { _VerticalSpacing = value; OnPropertyChanged(); } }
        private int _VerticalSpacing = 2;

        [PropertyVisibility(nameof(StripeMode), StripeMode.Vertical)]
        public int VerticalWidth { get => _VerticalWidth; set { _VerticalWidth = value; OnPropertyChanged(); } }
        private int _VerticalWidth = 1;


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

    /// <summary>
    /// https://stackoverflow.com/questions/24682797/python-opencv-drawing-line-width
    /// </summary>
    [DisplayName("隔行点亮")]
    public class PatternStripe : IPatternBase<PatternStripeConfig>
    {
        public override UserControl GetPatternEditor() => new StripeEditor(Config);


        public override string GetTemplateName()
        {
            string baseName = "Stripe" + "_" + Config.MainBrushTag + Config.AltBrushTag + "_" + 
                (Config.StripeMode == StripeMode.Horizontal ? $"H_{Config.HorizontalSpacing}_{Config.HorizontalWidth}" : $"V_{Config.VerticalSpacing}_{Config.VerticalWidth}");
            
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

            Scalar mainColor = Config.MainBrush.ToScalar();
            bool fullField = fovWidth == width && fovHeight == height;
            int startX = (width - fovWidth) / 2;
            int startY = (height - fovHeight) / 2;
            var area = new Rect(startX, startY, fovWidth, fovHeight);
            if (fovWidth <= 0 || fovHeight <= 0)
                return CreateEmptyField(height, width, area, mainColor, fullField);

            bool horizontal = Config.StripeMode == StripeMode.Horizontal;
            int spacing = Math.Max(1, horizontal ? Config.HorizontalSpacing : Config.VerticalSpacing);
            int stripeWidth = Math.Max(1, horizontal ? Config.HorizontalWidth : Config.VerticalWidth);
            Scalar altColor = Config.AltBrush.ToScalar();

            if (stripeWidth >= spacing)
            {
                if (fullField)
                    return new Mat(height, width, MatType.CV_8UC3, altColor);
                var filled = new Mat(height, width, MatType.CV_8UC3, mainColor);
                using var field = filled[area];
                field.SetTo(altColor);
                return filled;
            }

            if (horizontal)
            {
                var stripe = new Mat(height, width, MatType.CV_8UC3, mainColor);
                using var field = fullField ? null : stripe[area];
                Mat target = field ?? stripe;
                int count = 1 + (fovHeight - 1) / spacing;
                for (int index = 0; index < count; index++)
                {
                    int y = index * spacing;
                    using var band = target.RowRange(y, y + Math.Min(stripeWidth, fovHeight - y));
                    band.SetTo(altColor);
                }
                return stripe;
            }

            using var row = new Mat(1, fovWidth, MatType.CV_8UC3, mainColor);
            Span<Vec3b> pixels = row.AsSpan<Vec3b>();
            var altPixel = new Vec3b((byte)altColor.Val0, (byte)altColor.Val1, (byte)altColor.Val2);
            int columnCount = 1 + (fovWidth - 1) / spacing;
            for (int index = 0; index < columnCount; index++)
            {
                int x = index * spacing;
                pixels.Slice(x, Math.Min(stripeWidth, fovWidth - x)).Fill(altPixel);
            }

            if (fullField)
                return Cv2.Repeat(row, height, 1);

            var image = new Mat(height, width, MatType.CV_8UC3, mainColor);
            using var visible = image[area];
            Cv2.Repeat(row, fovHeight, 1, visible);
            return image;
        }

        private static Mat CreateEmptyField(int height, int width, Rect area, Scalar mainColor, bool fullField)
        {
            // Preserve the existing OpenCV behavior for empty and invalid dimensions.
            var empty = new Mat(area.Height, area.Width, MatType.CV_8UC3, mainColor);
            if (fullField)
                return empty;

            using (empty)
            {
                var image = new Mat(height, width, MatType.CV_8UC3, mainColor);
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
