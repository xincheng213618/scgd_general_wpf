using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.ImageEditor.Algorithms;
#pragma warning disable CS8602,CS8604
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Rasterized;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using ColorVision.UI.Extension;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLightBeads
{
    public record FindLightBeads(ImageProcessingContext ImageContext, DrawEditorContext DrawContext)
    {
        internal const string OverlayName = "ImageView.FindLightBeads.Result";

        public Task ExecuteAsync(FindLightBeadsConfig config, RoiRect roiRect) => ExecuteAsync(config, roiRect, null);

        internal async Task ExecuteAsync(FindLightBeadsConfig config, RoiRect roiRect, AnalysisWorkbenchReport? report)
        {
            Guid document = ImageContext.DocumentInstanceId;
            long revision = ImageContext.ImageRevision;
            long request = report == null ? 0 : AlgorithmResultOverlay.BeginRequest(DrawContext, OverlayName);
            bool IsCurrent() => ImageContext.IsCurrentImageRevision(revision)
                && (report == null || AlgorithmResultOverlay.IsCurrentRequest(DrawContext, OverlayName, request));
            if (report != null) ImageContext.AlgorithmOverlays.Remove(OverlayName);
            int threshold = config.Threshold, minSize = config.MinSize, maxSize = Math.Max(0, config.MaxSize);
            int rows = Math.Max(0, config.Rows), columns = Math.Max(0, config.Cols), radius = config.Radius, diameter = config.PoiDiameter;
            bool inspectDefects = config.InspectDefects, autoFitRadius = config.AutoFitRadius;
            double dimRatio = config.DimRatio;
            try
            {
                if (radius <= 0) throw new ArgumentOutOfRangeException(nameof(config), LocalizedText.Get("标注半径必须大于零。"));
                if (diameter <= 0) throw new ArgumentOutOfRangeException(nameof(config), LocalizedText.Get("POI 直径必须大于零。"));
                BitmapSource source = ImageContext.ViewBitmapSource as BitmapSource
                    ?? throw new InvalidOperationException(LocalizedText.Get("当前没有可检测的图像。"));
                // Reuse the format-aware boundary: RGB48 must not be passed as BGR48.
                // Copy the WPF source once instead of creating another full-sized cached HImage.
                using AlgorithmImageBuffer snapshot = ImageAlgorithmInputFactory.Copy(source);
                var (result, inspection, points, mask) = await Task.Run(() =>
                {
                    var (detection, grid) = InspectSnapshot(snapshot, roiRect, threshold, minSize, maxSize, rows, columns, dimRatio, inspectDefects);
                    // Native dark candidates and indeterminate cells are display-only, as in local Flow.
                    var measured = grid == null
                        ? detection.Centers.Select((p, index) => new RasterizedPoiPoint(p.X, p.Y, $"LED{index + 1:D5}")).ToArray()
                        : grid.Points.Where(p => p.Status != LightBeadStatus.Unknown)
                            .Select(p => new RasterizedPoiPoint(p.X, p.Y, $"R{p.Row}C{p.Column}")).ToArray();
                    double displayRadius = radius;
                    if (autoFitRadius)
                    {
                        double pitch = grid?.Grid is { } spacing
                            ? Math.Min(double.Hypot(spacing.ColumnX, spacing.ColumnY), double.Hypot(spacing.RowX, spacing.RowY))
                            : EstimateAlignedPitch(detection.Centers);
                        displayRadius = Math.Clamp(Math.Floor(pitch / 3), 1, radius);
                    }
                    var bitmap = grid == null
                        ? RasterizedPoiLayer.Rasterize(snapshot.Width, snapshot.Height, displayRadius,
                            detection.Centers.Select(p => new Point(p.X, p.Y)), detection.DarkCandidates.Select(p => new Point(p.X, p.Y)),
                            Colors.Red, Colors.Yellow)
                        : RasterizedPoiLayer.Rasterize(snapshot.Width, snapshot.Height, displayRadius,
                            grid.Points.Where(p => p.Status == LightBeadStatus.Normal).Select(p => new Point(p.X, p.Y)),
                            grid.Points.Where(p => p.Status != LightBeadStatus.Normal).Select(p => new Point(p.X, p.Y)),
                            Colors.LimeGreen, Colors.Red);
                    return (detection, grid, measured, bitmap);
                });
                if (!IsCurrent()) return;
                LocalAlgorithmPreferences.Current.Commit(config);
                var visual = new RasterizedPoiLayer(points, diameter, document, revision, mask);
                if (report == null)
                    DrawContext.DrawCanvas.AddVisualCommand(visual);
                else if (!ImageContext.TryRegisterAlgorithmOverlay(new(OverlayName, AlgorithmOverlayLifetime.Transient, []),
                    visual, document, revision, out _)) return;
                if (inspection == null)
                {
                    report?.Invoke(LocalizedText.Format($"亮点 {result.Centers.Count}，暗点候选 {result.DarkCandidates.Count}"), result.Centers.Count == 0,
                        metrics: [new("BrightCount", result.Centers.Count, "count"), new("DarkCandidates", result.DarkCandidates.Count, "count")]);
                    return;
                }
                void Details() => new LightBeadsResultWindow(inspection)
                {
                    Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner
                }.Show();
                if (report == null) Details();
                else report(LocalizedText.Format($"总数 {inspection.TotalCount}，正常 {inspection.NormalCount}，不良 {inspection.BadCount}，未知 {inspection.UnknownCount}"),
                    inspection.BadCount > 0 || inspection.UnknownCount > 0, Details,
                    [new("TotalCount", inspection.TotalCount, "count"), new("NormalCount", inspection.NormalCount, "count"),
                     new("BadCount", inspection.BadCount, "count"), new("UnknownCount", inspection.UnknownCount, "count")]);
            }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                if (report != null) report(ex.Message, true, null);
                else
                    MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, LocalizedText.Get("灯珠定位"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // Bright-only output has no fitted grid. Use the median of nearby aligned gaps for display
        // without requiring a regular array or changing any measurement coordinates.
        private static double EstimateAlignedPitch(IReadOnlyList<LightBeadCenter> centers)
        {
            var lastXByY = new Dictionary<int, int>();
            var lastYByX = new Dictionary<int, int>();
            var counts = new Dictionary<int, int>();
            int samples = 0;
            foreach (var (x, y) in centers)
            {
                int dx = lastXByY.TryGetValue(y, out int lastX) ? Math.Abs(x - lastX) : int.MaxValue;
                int dy = lastYByX.TryGetValue(x, out int lastY) ? Math.Abs(y - lastY) : int.MaxValue;
                lastXByY[y] = x;
                lastYByX[x] = y;
                int gap = Math.Min(dx, dy);
                if (gap is 0 or int.MaxValue) continue;
                counts[gap] = counts.GetValueOrDefault(gap) + 1;
                samples++;
            }
            if (samples < centers.Count / 2.0) return double.PositiveInfinity;
            int middle = samples / 2;
            foreach (var (gap, count) in counts.OrderBy(pair => pair.Key))
            {
                middle -= count;
                if (middle < 0) return gap;
            }
            return double.PositiveInfinity;
        }

        private static unsafe (LightBeadsDetectionResult, LightBeadsInspectionResult?) InspectSnapshot(AlgorithmImageBuffer snapshot,
            RoiRect roi, int threshold, int minSize, int maxSize, int rows, int columns, double dimRatio, bool inspect)
        {
            using var pin = snapshot.Data.Pin();
            var image = new HImage { cols = snapshot.Width, rows = snapshot.Height, channels = snapshot.Format.Channels(),
                depth = snapshot.Format.BitsPerChannel(), stride = snapshot.Stride, pData = (IntPtr)pin.Pointer, isDispose = true };
            return LightBeadsInspector.Locate(image, roi, inspect, threshold, minSize, maxSize, rows, columns, dimRatio);
        }
    }

    public class DVCMFindLightBeads : IDVContextMenu
    {
        private readonly ImageProcessingContext _imageContext;

        public DVCMFindLightBeads(ImageProcessingContext imageContext, DrawEditorContext drawContext, ImageViewConfig config)
            => _imageContext = imageContext;

        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Localization;
        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            if (!WorkbenchRegion.TryRoundedRectangle(_imageContext, obj, out var area, out var scope)) return [];
            return [WorkbenchRegion.RectangleItem(_imageContext, CMFindLightBeads.ActionId,
                Properties.Resources.Algorithm_FindLightBeads + "...", WorkbenchRegion.CanvasBounds(area, scope), scope)];
        }
    }

    public record class CMFindLightBeads(ImageProcessingContext ImageContext, DrawEditorContext DrawContext) : IIEditorToolContextMenu
    {
        internal const string ActionId = "FindLightBeads";

        public List<MenuItemMetadata> GetContextMenuItems() =>
        [
            new()
            {
                OwnerGuid = AlgorithmMenuGroups.Localization.Id,
                GuidId = ActionId,
                Order = 3,
                Header = Properties.Resources.Algorithm_FindLightBeads + "...",
                Command = new RelayCommand(_ => AnalysisWorkbenchTool.Open(ImageContext, WorkbenchMode.Analysis, ActionId))
            }
        ];
    }
}
