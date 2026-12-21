using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
#pragma warning disable CS8602,CS8604
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLuminousArea
{
    public record FindLuminousArea(ImageProcessingContext ImageContext, DrawEditorContext DrawContext)
    {
        private static readonly string[] CornerNames = ["左上 LT", "右上 RT", "右下 RB", "左下 LB"];

        internal static string CurvedMenuHeader => LocalizedText.Get("曲边发光区域定位");

        internal void ExecuteCurved(RoiRect roi) =>
            Execute(new FindLuminousAreaCorner { Algorithm = LuminousAreaDetectionMode.CurvedBoundary }, roi);

        public void Execute(FindLuminousAreaCorner findLuminousAreaCorner, RoiRect roiRect) =>
            _ = Execute(findLuminousAreaCorner, roiRect, null);

        internal Task Execute(FindLuminousAreaCorner findLuminousAreaCorner, RoiRect roiRect, AnalysisWorkbenchReport? report)
        {
            AlgorithmResultOverlay.ClearTagged(DrawContext, AlgorithmResultOverlay.FindLuminousAreaTag);
            long requestId = AlgorithmResultOverlay.BeginRequest(DrawContext, AlgorithmResultOverlay.FindLuminousAreaTag);

            ImageFrameLease? lease = ImageContext.AcquireImageFrame();
            if (lease == null) return Task.CompletedTask;
            if (findLuminousAreaCorner is FindLuminousAreaOptions options)
                LocalAlgorithmPreferences.Current.Commit(options);

            long revision = lease.Revision;
            return Task.Run(async () =>
            {
                LuminousAreaDetectionResult detectionResult;
                int imageWidth;
                int imageHeight;
                try
                {
                    using (lease)
                    {
                        imageWidth = lease.Width;
                        imageHeight = lease.Height;
                        detectionResult = LuminousAreaDetector.Detect(lease.Image, roiRect, findLuminousAreaCorner);
                    }
                }
                catch (Exception error)
                {
                    await ImageContext.Dispatcher.InvokeAsync(() =>
                    {
                        if (IsCurrent()) ShowFailure(error.Message);
                    });
                    return;
                }

                await ImageContext.Dispatcher.InvokeAsync(() =>
                {
                    if (!IsCurrent()) return;

                    if (!detectionResult.HasValidCorners && !detectionResult.HasValidContour)
                    {
                        ShowFailure(LuminousAreaDetector.GetFailureMessage(detectionResult));
                        return;
                    }

                    RenderResult(detectionResult);
                    if (report != null)
                        report(BuildResultMessage(detectionResult, roiRect, imageWidth, imageHeight), detectionResult.Warnings.Count > 0,
                            metrics: CollectMetrics(detectionResult));
                    else
                        ShowResultDialog(detectionResult, roiRect, imageWidth, imageHeight);
                });
            });

            bool IsCurrent() => ImageContext.IsCurrentImageRevision(revision)
                && AlgorithmResultOverlay.IsCurrentRequest(DrawContext, AlgorithmResultOverlay.FindLuminousAreaTag, requestId);

            void ShowFailure(string message)
            {
                if (report != null) report(message, true);
                else MessageBox.Show(message, LocalizedText.Get("发光区定位"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RenderResult(LuminousAreaDetectionResult result)
        {
            if (result.HasValidContour)
            {
                LuminousAreaOverlayRenderer.RenderContour(ImageContext, DrawContext, result.Contour, result.EnclosingQuadrilateral);
                return;
            }

            const string tag = AlgorithmResultOverlay.FindLuminousAreaTag;
            double pixelToDipX = LuminousAreaDetector.GetPixelToDipScale(ImageContext.Config.GetProperties<double>(ImageViewPropertyKeys.DpiX));
            double pixelToDipY = LuminousAreaDetector.GetPixelToDipScale(ImageContext.Config.GetProperties<double>(ImageViewPropertyKeys.DpiY));
            Point Position(LuminousAreaPoint point) => new(point.X * pixelToDipX, point.Y * pixelToDipY);
            double zoom = AlgorithmResultOverlay.GetZoom(DrawContext);
            Pen pen = new(Brushes.DeepSkyBlue, 1.5 / zoom);
            Point[] corners = result.Corners.Select(Position).ToArray();
            AlgorithmResultOverlay.AddPolygon(DrawContext, corners, pen, tag);

            Point center = new(corners.Average(point => point.X), corners.Average(point => point.Y));
            Vector topDirection = corners[1] - corners[0];
            double leftLength = (corners[3] - corners[0]).Length;
            double armLength = Math.Clamp(Math.Min(topDirection.Length, leftLength) * 0.08, 24 / zoom, 240 / zoom);
            if (topDirection.Length > 0)
            {
                topDirection.Normalize();
                Vector verticalDirection = new(-topDirection.Y, topDirection.X);
                AlgorithmResultOverlay.AddLine(DrawContext, center - topDirection * armLength, center + topDirection * armLength, pen, tag);
                AlgorithmResultOverlay.AddLine(DrawContext, center - verticalDirection * armLength, center + verticalDirection * armLength, pen.CloneCurrentValue(), tag);
            }
        }

        private static List<AnalysisWorkbenchMetric> CollectMetrics(LuminousAreaDetectionResult result)
        {
            bool contour = result.HasValidContour;
            var corners = contour ? result.EnclosingQuadrilateral : result.Corners;
            var bounds = LuminousAreaDetector.GetBoundingRect(result);
            List<AnalysisWorkbenchMetric> metrics =
            [
                new("CenterX", contour ? result.ContourCenter?.X : corners.Average(p => p.X), "px"),
                new("CenterY", contour ? result.ContourCenter?.Y : corners.Average(p => p.Y), "px"),
                new("Confidence", result.Confidence),
                new("BoundsX", bounds.X, "px"), new("BoundsY", bounds.Y, "px"),
                new("Width", bounds.Width, "px"), new("Height", bounds.Height, "px")
            ];
            if (contour) metrics.Add(new("ContourPoints", result.Contour.Count, "count"));
            else metrics.Add(new("RotationAngle", Math.Atan2(corners[1].Y - corners[0].Y, corners[1].X - corners[0].X) * 180 / Math.PI, "°"));
            string[] names = ["LT", "RT", "RB", "LB"];
            for (int i = 0; i < Math.Min(corners.Count, names.Length); i++)
            {
                metrics.Add(new(names[i] + "_X", corners[i].X, "px"));
                metrics.Add(new(names[i] + "_Y", corners[i].Y, "px"));
            }
            return metrics;
        }

        internal static string BuildResultMessage(LuminousAreaDetectionResult result, RoiRect roi, int imageWidth, int imageHeight)
        {
            ArgumentNullException.ThrowIfNull(result);

            bool contourMode = result.HasValidContour;
            MRect bounds = LuminousAreaDetector.GetBoundingRect(result);

            StringBuilder message = new();
            message.AppendLine("发光区定位成功");
            message.AppendLine();
            message.AppendLine($"算法：{result.Algorithm}");
            message.AppendLine($"图像尺寸：{imageWidth} × {imageHeight} px");
            message.AppendLine(roi.Width > 0 && roi.Height > 0
                ? $"搜索区域：X={roi.X}, Y={roi.Y}, W={roi.Width}, H={roi.Height}"
                : "搜索区域：全图");
            if (contourMode)
            {
                if (result.ContourCenter is LuminousAreaPoint center)
                    message.AppendLine($"轮廓中心：({center.X:F3}, {center.Y:F3}) px");

                message.AppendLine($"轮廓点数：{result.Contour.Count}");
            }
            else
            {
                double centerX = result.Corners.Average(point => point.X);
                double centerY = result.Corners.Average(point => point.Y);
                LuminousAreaPoint lt = result.Corners[0];
                LuminousAreaPoint rt = result.Corners[1];
                double angle = Math.Atan2(rt.Y - lt.Y, rt.X - lt.X) * 180 / Math.PI;
                message.AppendLine($"中心：({centerX:F3}, {centerY:F3}) px");
                message.AppendLine($"旋转角度：{angle:F4}°");
            }
            string confidenceLabel = contourMode ? "最弱弧边缘对比度（参考）" : "可信度";
            message.AppendLine($"{confidenceLabel}：{(result.Confidence.HasValue ? result.Confidence.Value.ToString("F3") : "N/A")}");
            message.AppendLine($"外接矩形：X={bounds.X}, Y={bounds.Y}, W={bounds.Width}, H={bounds.Height}");
            message.AppendLine();
            message.AppendLine(contourMode ? "外接四边形（橙色虚线，原图像素）：" : "四角坐标（原图像素）：");
            IReadOnlyList<LuminousAreaPoint> corners = contourMode ? result.EnclosingQuadrilateral : result.Corners;
            for (int index = 0; index < corners.Count; index++)
            {
                LuminousAreaPoint corner = corners[index];
                message.AppendLine($"  {CornerNames[index]}：({corner.X:F3}, {corner.Y:F3})");
            }

            if (result.SideQuality.Count > 0)
            {
                message.AppendLine();
                message.AppendLine("边缘质量：");
                foreach (LuminousAreaSideQuality side in result.SideQuality)
                {
                    string score = side.Score.HasValue ? side.Score.Value.ToString("F3") : "N/A";
                    string metrics = string.Join(", ", side.Metrics.OrderBy(item => item.Key).Select(item => $"{item.Key}={item.Value:F3}"));
                    message.AppendLine(string.IsNullOrEmpty(metrics)
                        ? $"  {side.Side}：score={score}"
                        : $"  {side.Side}：score={score}, {metrics}");
                }
            }

            string warningMessage = LuminousAreaDetector.GetWarningMessage(result);
            if (!string.IsNullOrEmpty(warningMessage))
            {
                message.AppendLine();
                message.AppendLine("警告：");
                message.Append(warningMessage);
            }

            return message.ToString().TrimEnd();
        }

        private static void ShowResultDialog(LuminousAreaDetectionResult result, RoiRect roi, int imageWidth, int imageHeight)
        {
            bool hasWarnings = result.Warnings.Count > 0;
            string title = hasWarnings ? "发光区定位结果（需复核）" : "发光区定位结果";
            MessageBoxImage icon = hasWarnings ? MessageBoxImage.Warning : MessageBoxImage.Information;
            string message = BuildResultMessage(result, roi, imageWidth, imageHeight);
            Window? owner = Application.Current.GetActiveWindow();
            if (owner != null)
            {
                MessageBox.Show(owner, message, title, MessageBoxButton.OK, icon);
            }
            else
            {
                MessageBox.Show(message, title, MessageBoxButton.OK, icon);
            }
        }
    }
    public class DVCMFindLuminousArea : IDVContextMenu
    {
        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Localization;

        private readonly ImageProcessingContext _imageContext;
        private readonly DrawEditorContext _drawContext;
        private readonly ImageViewConfig _config;

        public DVCMFindLuminousArea(ImageProcessingContext imageContext, DrawEditorContext drawContext, ImageViewConfig config)
        {
            _imageContext = imageContext;
            _drawContext = drawContext;
            _config = config;
        }

        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            List<MenuItem> menuItems = new();
            if (obj is not IRectangle dvRectangle) return menuItems;

            using ImageFrameLease? lease = _imageContext.AcquireImageFrame();
            if (lease == null) return menuItems;
            HImage hImage = lease.Image;
            double DpiScaleX = LuminousAreaDetector.GetDipToPixelScale(
                _config.GetProperties<double>(ImageViewPropertyKeys.DpiX));
            double DpiScaleY = LuminousAreaDetector.GetDipToPixelScale(
                _config.GetProperties<double>(ImageViewPropertyKeys.DpiY));

            // 图像尺寸
            int imgWidth = hImage.cols;
            int imgHeight = hImage.rows;

            // 用户绘制的矩形
            double left = dvRectangle.Rect.Left * DpiScaleX;
            double top = dvRectangle.Rect.Top * DpiScaleY;
            double right = dvRectangle.Rect.Right * DpiScaleX;
            double bottom = dvRectangle.Rect.Bottom * DpiScaleY;
            int x = (int)Math.Floor(left);
            int y = (int)Math.Floor(top);
            int w = (int)Math.Ceiling(right) - x;
            int h = (int)Math.Ceiling(bottom) - y;

            // 先保证宽高为正
            if (w <= 0 || h <= 0)
            {
                return menuItems;
            }

            // 与图像交集：裁剪到 [0, imgWidth/Height)
            int x2 = x + w;
            int y2 = y + h;

            int roiX = Math.Max(0, x);
            int roiY = Math.Max(0, y);
            int roiX2 = Math.Min(imgWidth, x2);
            int roiY2 = Math.Min(imgHeight, y2);

            int roiW = roiX2 - roiX;
            int roiH = roiY2 - roiY;

            // 如果没有交集或太小，则直接提示
            if (roiW <= 0 || roiH <= 0)
            {
                return menuItems;
            }

            RoiRect roi = new(roiX, roiY, roiW, roiH);
            var menuItem = new MenuItem { Header = ColorVision.ImageEditor.Properties.Resources.Algorithm_FindLuminousArea + "..." };
            menuItem.Click += (s, e) =>
            {
                var findLuminousAreaCorner = LocalAlgorithmPreferences.Current.Create<FindLuminousAreaOptions>();
                var PropertyEditorWindow = new PropertyEditorWindow(findLuminousAreaCorner) { Title = ColorVision.ImageEditor.Properties.Resources.Algorithm_FindLuminousArea, Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner };
                PropertyEditorWindow.Submitted += (_, _) =>
                {
                    new FindLuminousArea(_imageContext, _drawContext).Execute(findLuminousAreaCorner, roi);
                };
                PropertyEditorWindow.ShowDialog();
            };
            menuItems.Add(menuItem);

            MenuItem curvedItem = new() { Header = FindLuminousArea.CurvedMenuHeader };
            curvedItem.Click += (_, _) => new FindLuminousArea(_imageContext, _drawContext).ExecuteCurved(roi);
            menuItems.Add(curvedItem);
            return menuItems;
        }
    }

    public record class CMFindLuminousArea(ImageProcessingContext ImageContext, DrawEditorContext DrawContext) : IIEditorToolContextMenu
    {
        public List<MenuItemMetadata> GetContextMenuItems()
        {
            var MenuItemMetadatas = new List<MenuItemMetadata>();

            RelayCommand FindLuminousAreaCommand = new(o =>
            {
                var findLuminousAreaCorner = LocalAlgorithmPreferences.Current.Create<FindLuminousAreaOptions>();
                var PropertyEditorWindow = new PropertyEditorWindow(findLuminousAreaCorner) { Title = ColorVision.ImageEditor.Properties.Resources.Algorithm_FindLuminousArea, Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner };
                PropertyEditorWindow.Submitted += (_, _) =>
                {
                    new FindLuminousArea(ImageContext, DrawContext).Execute(findLuminousAreaCorner, new RoiRect());
                };
                PropertyEditorWindow.ShowDialog();
            });
            MenuItemMetadatas.Add(new MenuItemMetadata()
            {
                OwnerGuid = AlgorithmMenuGroups.Localization.Id,
                GuidId = "FindLuminousAreaCorner",
                Order = 2,
                Header = ColorVision.ImageEditor.Properties.Resources.Algorithm_FindLuminousArea + "...",
                Command = FindLuminousAreaCommand
            });
            MenuItemMetadatas.Add(new MenuItemMetadata()
            {
                OwnerGuid = AlgorithmMenuGroups.Localization.Id,
                GuidId = "FindLuminousAreaCurvedBoundary",
                Order = 2,
                Header = FindLuminousArea.CurvedMenuHeader,
                Command = new RelayCommand(_ => new FindLuminousArea(ImageContext, DrawContext).ExecuteCurved(default))
            });
            return MenuItemMetadatas;
        }
    }
}
