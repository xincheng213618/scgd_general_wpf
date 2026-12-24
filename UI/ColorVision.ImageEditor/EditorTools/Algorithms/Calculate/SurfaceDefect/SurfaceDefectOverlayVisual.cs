using ColorVision.ImageEditor.Draw;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SurfaceDefect
{
    public sealed class SurfaceDefectOverlayVisual : DrawingVisual, ILayoutScaleDrawingVisual
    {
        private readonly IReadOnlyList<SurfaceDefectItem> _defects;
        private readonly double _pixelToDipX;
        private readonly double _pixelToDipY;
        private double _scale = 1.0;

        public SurfaceDefectOverlayVisual(IReadOnlyList<SurfaceDefectItem> defects) : this(defects, null) { }

        internal SurfaceDefectOverlayVisual(IReadOnlyList<SurfaceDefectItem> defects, BitmapSource? image)
        {
            _defects = defects;
            _pixelToDipX = image is { DpiX: > 0 } ? 96.0 / image.DpiX : 1;
            _pixelToDipY = image is { DpiY: > 0 } ? 96.0 / image.DpiY : 1;
            Render();
        }

        public void ApplyLayoutScale(DrawingVisualScaleContext context)
        {
            _scale = context.IsLayoutUpdated ? context.Scale : Math.Max(context.TextFontSizeOverride / 10.0, 0.5);
            if (double.IsNaN(_scale) || double.IsInfinity(_scale) || _scale <= 0)
            {
                _scale = 1.0;
            }

            Render();
        }

        private void Render()
        {
            using DrawingContext dc = RenderOpen();
            double stroke = Math.Max(_scale, 0.5);
            double fontSize = Math.Max(11.0 * _scale, 7.0);
            double padding = Math.Max(3.0 * _scale, 2.0);
            double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            foreach (SurfaceDefectItem defect in _defects)
            {
                Rect rect = new(defect.X * _pixelToDipX, defect.Y * _pixelToDipY,
                    Math.Max(defect.W, 1) * _pixelToDipX, Math.Max(defect.H, 1) * _pixelToDipY);
                SolidColorBrush brush = GetBrush(defect);
                Pen pen = new(brush, GetStroke(defect, stroke));
                if (string.Equals(defect.Polarity, "dark", StringComparison.OrdinalIgnoreCase))
                {
                    pen.DashStyle = DashStyles.Dash;
                }

                dc.DrawRectangle(null, pen, rect);
                DrawLabel(dc, defect, rect, brush, fontSize, padding, pixelsPerDip);
            }
        }

        private static double GetStroke(SurfaceDefectItem defect, double stroke)
        {
            return defect.Grade switch
            {
                "critical" => stroke * 2.0,
                "major" => stroke * 1.7,
                "minor" => stroke * 1.3,
                _ => stroke
            };
        }

        private static SolidColorBrush GetBrush(SurfaceDefectItem defect)
        {
            return defect.Grade switch
            {
                "critical" => Brushes.Red,
                "major" => Brushes.OrangeRed,
                "minor" => Brushes.Gold,
                _ when string.Equals(defect.Polarity, "dark", StringComparison.OrdinalIgnoreCase) => Brushes.DeepSkyBlue,
                _ => Brushes.LawnGreen
            };
        }

        private static void DrawLabel(DrawingContext dc, SurfaceDefectItem defect, Rect rect, SolidColorBrush brush, double fontSize, double padding, double pixelsPerDip)
        {
            string text = $"{defect.Id}:{defect.Type}/{defect.Grade} {defect.Severity.ToString("F2", CultureInfo.InvariantCulture)}";
            FormattedText formattedText = new(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),
                fontSize,
                Brushes.White,
                pixelsPerDip);

            double x = rect.Left;
            double y = Math.Max(0, rect.Top - formattedText.Height - padding * 2);
            Rect background = new(x, y, formattedText.Width + padding * 2, formattedText.Height + padding * 2);
            SolidColorBrush backgroundBrush = new(Color.FromArgb(205, brush.Color.R, brush.Color.G, brush.Color.B));
            dc.DrawRoundedRectangle(backgroundBrush, null, background, 2 * padding, 2 * padding);
            dc.DrawText(formattedText, new Point(x + padding, y + padding));
        }
    }

    public sealed class SurfaceDefectConfig
    {
        [JsonProperty("channel")]
        public int Channel { get; set; } = -1;

        [JsonProperty("scales")]
        public List<int> Scales { get; set; } = new() { 31, 61, 121 };

        [JsonProperty("darkThreshold")]
        public double DarkThreshold { get; set; } = 1.5;

        [JsonProperty("brightThreshold")]
        public double BrightThreshold { get; set; } = 1.5;

        [JsonProperty("minArea")]
        public int MinArea { get; set; } = 8;

        [JsonProperty("maxArea")]
        public int MaxArea { get; set; } = 200000;

        [JsonProperty("muraMinArea")]
        public int MuraMinArea { get; set; } = 1000;

        [JsonProperty("openKernel")]
        public int OpenKernel { get; set; } = 1;

        [JsonProperty("closeKernel")]
        public int CloseKernel { get; set; } = 3;

        [JsonProperty("mergeDistance")]
        public int MergeDistance { get; set; } = 3;

        [JsonProperty("maxDefects")]
        public int MaxDefects { get; set; } = 1000;

        [JsonProperty("enableDark")]
        public bool EnableDark { get; set; } = true;

        [JsonProperty("enableBright")]
        public bool EnableBright { get; set; } = true;

        [JsonProperty("enableLineDetect")]
        public bool EnableLineDetect { get; set; } = true;

        [JsonProperty("lineAspectRatio")]
        public double LineAspectRatio { get; set; } = 8.0;

        [JsonProperty("minSeverity")]
        public double MinSeverity { get; set; }

        [JsonProperty("minorSeverity")]
        public double MinorSeverity { get; set; } = 0.25;

        [JsonProperty("majorSeverity")]
        public double MajorSeverity { get; set; } = 1.0;

        [JsonProperty("criticalSeverity")]
        public double CriticalSeverity { get; set; } = 3.0;
    }

    public sealed class SurfaceDefectNativeResult
    {
        [JsonProperty("algorithm")]
        public string? Algorithm { get; set; }

        [JsonProperty("version")]
        public string? Version { get; set; }

        [JsonProperty("success")]
        public bool Success { get; set; }

        [JsonProperty("statusCode")]
        public string? StatusCode { get; set; }

        [JsonProperty("message")]
        public string? Message { get; set; }

        [JsonProperty("count")]
        public int Count { get; set; }

        [JsonProperty("image")]
        public SurfaceDefectImageInfo? Image { get; set; }

        [JsonProperty("summary")]
        public SurfaceDefectSummary? Summary { get; set; }

        [JsonProperty("defects")]
        public List<SurfaceDefectItem> Defects { get; set; } = new();

        [JsonIgnore]
        public string RawJson { get; set; } = string.Empty;
    }

    public sealed class SurfaceDefectImageInfo
    {
        [JsonProperty("width")]
        public int Width { get; set; }

        [JsonProperty("height")]
        public int Height { get; set; }

        [JsonProperty("roi")]
        public SurfaceDefectRect? Roi { get; set; }
    }

    public sealed class SurfaceDefectSummary
    {
        [JsonProperty("defectCount")]
        public int DefectCount { get; set; }

        [JsonProperty("darkCount")]
        public int DarkCount { get; set; }

        [JsonProperty("brightCount")]
        public int BrightCount { get; set; }

        [JsonProperty("maxSeverity")]
        public double MaxSeverity { get; set; }

        [JsonProperty("meanSeverity")]
        public double MeanSeverity { get; set; }

        [JsonProperty("grade")]
        public string? Grade { get; set; }
    }

    public sealed class SurfaceDefectItem
    {
        [JsonProperty("id")]
        public int Id { get; set; }

        [JsonProperty("type")]
        public string? Type { get; set; }

        [JsonProperty("polarity")]
        public string? Polarity { get; set; }

        [JsonProperty("grade")]
        public string? Grade { get; set; }

        [JsonProperty("scale")]
        public int Scale { get; set; }

        [JsonProperty("x")]
        public int X { get; set; }

        [JsonProperty("y")]
        public int Y { get; set; }

        [JsonProperty("w")]
        public int W { get; set; }

        [JsonProperty("h")]
        public int H { get; set; }

        [JsonProperty("centerX")]
        public double CenterX { get; set; }

        [JsonProperty("centerY")]
        public double CenterY { get; set; }

        [JsonProperty("area")]
        public int Area { get; set; }

        [JsonProperty("meanDelta")]
        public double MeanDelta { get; set; }

        [JsonProperty("minDelta")]
        public double MinDelta { get; set; }

        [JsonProperty("maxDelta")]
        public double MaxDelta { get; set; }

        [JsonProperty("maxDeltaAbs")]
        public double MaxDeltaAbs { get; set; }

        [JsonProperty("severity")]
        public double Severity { get; set; }

        [JsonProperty("aspectRatio")]
        public double AspectRatio { get; set; }

        [JsonProperty("fillRatio")]
        public double FillRatio { get; set; }

        [JsonProperty("boundingRect")]
        public SurfaceDefectRect? BoundingRect { get; set; }

        [JsonIgnore]
        public string RectDisplay => BoundingRect?.Display ?? $"X:{X} Y:{Y} W:{W} H:{H}";
    }

    public sealed class SurfaceDefectRect
    {
        [JsonProperty("x")]
        public int X { get; set; }

        [JsonProperty("y")]
        public int Y { get; set; }

        [JsonProperty("w")]
        public int W { get; set; }

        [JsonProperty("h")]
        public int H { get; set; }

        [JsonIgnore]
        public string Display => $"X:{X} Y:{Y} W:{W} H:{H}";
    }

    public sealed record SurfaceDefectSummaryRow(string Name, string Value, string Description);
}
