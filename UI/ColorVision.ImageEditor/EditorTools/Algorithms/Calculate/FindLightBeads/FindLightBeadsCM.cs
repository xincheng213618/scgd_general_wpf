using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.ImageEditor.Algorithms;
#pragma warning disable CS8602,CS8604
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Draw;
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
            int rows = Math.Max(0, config.Rows), columns = Math.Max(0, config.Cols), radius = config.Radius;
            bool inspectDefects = config.InspectDefects;
            double dimRatio = config.DimRatio;
            try
            {
                if (radius <= 0) throw new ArgumentOutOfRangeException(nameof(config), LocalizedText.Get("标注半径必须大于零。"));
                BitmapSource source = ImageContext.ViewBitmapSource as BitmapSource
                    ?? throw new InvalidOperationException(LocalizedText.Get("当前没有可检测的图像。"));
                // Reuse the format-aware boundary: RGB48 must not be passed as BGR48.
                // Copy the WPF source once instead of creating another full-sized cached HImage.
                using AlgorithmImageBuffer snapshot = ImageAlgorithmInputFactory.Copy(source);
                var (result, inspection) = await Task.Run(() =>
                    InspectSnapshot(snapshot, roiRect, threshold, minSize, maxSize, rows, columns, dimRatio, inspectDefects));
                if (!IsCurrent()) return;
                LocalAlgorithmPreferences.Current.Commit(config);
                var visual = inspection == null
                    ? new DensePointVisual(result.Centers.Select(point => new Point(point.X, point.Y)),
                        result.DarkCandidates.Select(point => new Point(point.X, point.Y)), radius, DrawContext.DrawCanvas.Scale)
                    : new DensePointVisual(inspection.Points.Where(point => point.Status == LightBeadStatus.Normal).Select(point => new Point(point.X, point.Y)),
                        inspection.Points.Where(point => point.Status != LightBeadStatus.Normal).Select(point => new Point(point.X, point.Y)),
                        radius, DrawContext.DrawCanvas.Scale, Brushes.LimeGreen, Brushes.Red);
                if (report == null)
                    DrawContext.DrawCanvas.AddVisualCommand(visual);
                // Dense tiles can take time to render. Register against the measured frame, never a newer live frame.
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

        private static unsafe (LightBeadsDetectionResult, LightBeadsInspectionResult?) InspectSnapshot(AlgorithmImageBuffer snapshot,
            RoiRect roi, int threshold, int minSize, int maxSize, int rows, int columns, double dimRatio, bool inspect)
        {
            using var pin = snapshot.Data.Pin();
            var image = new HImage { cols = snapshot.Width, rows = snapshot.Height, channels = snapshot.Format.Channels(),
                depth = snapshot.Format.BitsPerChannel(), stride = snapshot.Stride, pData = (IntPtr)pin.Pointer, isDispose = true };
            LightBeadsDetectionResult detection = LightBeadsDetector.Detect(image, roi, threshold, minSize, maxSize);
            return (detection, inspect ? LightBeadsInspector.Inspect(image, detection.Centers, rows, columns, dimRatio, threshold) : null);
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
