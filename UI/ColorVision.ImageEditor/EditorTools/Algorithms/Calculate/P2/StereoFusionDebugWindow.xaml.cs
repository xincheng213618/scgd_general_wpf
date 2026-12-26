using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Themes;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2
{
    public partial class StereoFusionDebugWindow : Window
    {
        internal StereoFusionDebugWindow(BitmapSource left, StereoFusionInput input, P2NativeResult result)
        {
            InitializeComponent();
            this.ApplyCaption();
            SetLeft(left.IsFrozen ? left : left.CloneCurrentValue());
            SetRight(input.RightImage, input.RightFile);
            Settings.Text = input.Configuration;
            ApplyResult(result);
        }

        private void SetLeft(BitmapSource left)
        {
            LeftInfoText.Text = LocalizedText.Format($"左图：当前编辑器图像 ({left.PixelWidth} x {left.PixelHeight})");
            LeftPreview.Source = left;
        }

        private void SetRight(BitmapSource right, string path)
        {
            RightPreview.Source = right;
            RightInfoText.Text = LocalizedText.Format($"右图：{Path.GetFileName(path)} ({right.PixelWidth} x {right.PixelHeight})");
        }

        internal static string Summary(JObject json) => string.Format(
            CultureInfo.InvariantCulture,
            LocalizedText.Get("有效点: {0}/5    深度: {1:F2} mm    重投影: {2:F3} px    Confidence: {3:F3}"),
            json.Value<int?>("validPointCount") ?? 0,
            json.Value<double?>("meanDepthMm") ?? 0.0,
            json.Value<double?>("meanReprojectionErrorPixels") ?? 0.0,
            json.Value<double?>("confidence") ?? 0.0);

        internal static string Status(JObject json)
        {
            string warnings = json["warnings"] is JArray array && array.Count > 0
                ? $"    Warning: {string.Join("; ", array.Values<string>())}" : string.Empty;
            return $"StatusCode: {json.Value<string>("statusCode")}    {json.Value<string>("message")}{warnings}";
        }

        private void ApplyResult(P2NativeResult result)
        {
            ResultText.Text = P2NativeJson.Format(result.RawJson);
            PointsGrid.ItemsSource = BuildPointRows(result.Json);
            SummaryText.Text = Summary(result.Json);
            StatusText.Text = Status(result.Json);
            if (LeftPreview.Source is BitmapSource left && RightPreview.Source is BitmapSource right)
            {
                LeftPointOverlay.SetResult(result.Json, true, left.PixelWidth, left.PixelHeight);
                RightPointOverlay.SetResult(result.Json, false, right.PixelWidth, right.PixelHeight);
            }
        }

        private static List<StereoPointRow> BuildPointRows(JObject result)
        {
            List<StereoPointRow> rows = new();
            foreach (JObject item in result["points"]?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                JObject? left = item["leftPoint"] as JObject;
                JObject? right = item["rightPoint"] as JObject;
                JObject? point = item["pointMm"] as JObject;
                double leftError = item.Value<double?>("leftReprojectionErrorPixels") ?? 0.0;
                double rightError = item.Value<double?>("rightReprojectionErrorPixels") ?? 0.0;
                rows.Add(new StereoPointRow(
                    item.Value<string>("role") ?? string.Empty,
                    Coordinate(left),
                    Coordinate(right),
                    point?.Value<double?>("x") ?? 0.0,
                    point?.Value<double?>("y") ?? 0.0,
                    point?.Value<double?>("z") ?? 0.0,
                    item.Value<double?>("parallaxPixels") ?? 0.0,
                    Math.Max(leftError, rightError),
                    item.Value<double?>("confidence") ?? 0.0,
                    item.Value<string>("status") ?? string.Empty));
            }
            return rows;
        }

        private static string Coordinate(JObject? point)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0:F1}, {1:F1}",
                point?.Value<double?>("x") ?? 0.0,
                point?.Value<double?>("y") ?? 0.0);
        }

        private void CopyConfig_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText(P2NativeJson.Format(Settings.Text));
            StatusText.Text = LocalizedText.Get("配置 JSON 已复制。");
        }

        private void CopyResult_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText(ResultText.Text);
            StatusText.Text = LocalizedText.Get("结果 JSON 已复制。");
        }
    }

    public sealed record StereoPointRow(
        string Role,
        string Left,
        string Right,
        double X,
        double Y,
        double Z,
        double Parallax,
        double Reprojection,
        double Confidence,
        string Status);

    public sealed class StereoPointPreviewOverlay : FrameworkElement
    {
        private JObject? _result;
        private bool _left;
        private int _pixelWidth;
        private int _pixelHeight;

        internal void SetResult(JObject result, bool left, int pixelWidth, int pixelHeight)
        {
            _result = result;
            _left = left;
            _pixelWidth = pixelWidth;
            _pixelHeight = pixelHeight;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            if (_result == null || _pixelWidth <= 0 || _pixelHeight <= 0 || ActualWidth <= 0.0 || ActualHeight <= 0.0)
            {
                return;
            }

            double scale = Math.Min(ActualWidth / _pixelWidth, ActualHeight / _pixelHeight);
            double offsetX = (ActualWidth - _pixelWidth * scale) * 0.5;
            double offsetY = (ActualHeight - _pixelHeight * scale) * 0.5;
            foreach (JObject item in _result["points"]?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                JObject? point = item[_left ? "leftPoint" : "rightPoint"] as JObject;
                if (point == null) continue;

                Point center = new(
                    offsetX + (point.Value<double?>("x") ?? 0.0) * scale,
                    offsetY + (point.Value<double?>("y") ?? 0.0) * scale);
                Brush brush = item.Value<bool?>("valid") == true ? Brushes.LawnGreen : Brushes.OrangeRed;
                Pen pen = new(brush, 1.5);
                drawingContext.DrawEllipse(null, pen, center, 5.0, 5.0);
                drawingContext.DrawLine(pen, new Point(center.X - 7.0, center.Y), new Point(center.X + 7.0, center.Y));
                drawingContext.DrawLine(pen, new Point(center.X, center.Y - 7.0), new Point(center.X, center.Y + 7.0));

                FormattedText label = new(
                    item.Value<string>("role") ?? string.Empty,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"),
                    11.0,
                    brush,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
                drawingContext.DrawText(label, new Point(center.X + 7.0, center.Y - label.Height - 2.0));
            }
        }
    }
}
