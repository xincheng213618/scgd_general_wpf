using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.GridDistortion
{
    internal static class GridDistortionImageViewRunner
    {
        internal static async Task RunAsync(ImageProcessingContext imageContext, DrawEditorContext drawContext, RoiRect roi,
            GridDistortionOptions options, AnalysisWorkbenchReport report)
        {
            long request = AlgorithmResultOverlay.BeginRequest(drawContext, AlgorithmResultOverlay.GridDistortionTag);
            AlgorithmResultOverlay.ClearTagged(drawContext, AlgorithmResultOverlay.GridDistortionTag);
            if (!options.TryValidate(out string error))
            {
                report(error, true);
                return;
            }
            GridDistortionOptions snapshot = new()
            {
                ExpectedRows = options.ExpectedRows, ExpectedCols = options.ExpectedCols, BrightTarget = options.BrightTarget,
                MaxProcessingSize = options.MaxProcessingSize, MinimumContrast = options.MinimumContrast,
                MaximumGridResidualFraction = options.MaximumGridResidualFraction
            };
            ImageFrameLease? lease = imageContext.AcquireImageFrame();
            if (lease == null)
            {
                report(LocalizedText.Get("请先打开待分析图像。"), true);
                return;
            }
            LocalAlgorithmPreferences.Current.Commit(snapshot);
            long revision = lease.Revision;
            await Task.Run(async () =>
            {
                GridDistortionResult result;
                GridDistortionAnalysis? analysis = null;
                try
                {
                    using (lease) result = GridDistortionNative.Run(lease.Image, roi, snapshot);
                    if (result.Success)
                    {
                        try { analysis = GridDistortionAnalysis.Calculate(result); }
                        catch (ArgumentException ex)
                        {
                            result = result with { Success = false, StatusCode = "InvalidGridGeometry", Message = ex.Message, InteropDiagnostic = ex.Message, Metrics = null };
                        }
                    }
                }
                catch (Exception ex)
                {
                    result = GridDistortionResult.CreateFailure("AnalysisFailed", ex.Message);
                }
                await imageContext.Dispatcher.InvokeAsync(() =>
                {
                    if (!imageContext.IsCurrentImageRevision(revision) ||
                        !AlgorithmResultOverlay.IsCurrentRequest(drawContext, AlgorithmResultOverlay.GridDistortionTag, request)) return;
                    RenderResult(imageContext, drawContext, result);
                    var metrics = analysis == null ? null : CollectMetrics(analysis);
                    var csv = metrics == null ? null : new WorkbenchCsv("GridDistortionV2", imageContext.Config.FilePath, DateTime.Now, metrics);
                    void ShowDetails() => new GridDistortionResultWindow(result, analysis, csv) { Owner = Application.Current.GetActiveWindow() }.Show();
                    report(BuildWorkbenchSummary(result, analysis), !result.Success || result.Warnings.Count > 0, ShowDetails, metrics);
                });
            });
        }

        internal static AnalysisWorkbenchMetric[] CollectMetrics(GridDistortionAnalysis analysis)
        {
            var nine = analysis.ReferencePoint9;
            return
            [
                new("HorizontalTVDistortion", analysis.StandardTv.HorizontalPercent, "%"),
                new("VerticalTVDistortion", analysis.StandardTv.VerticalPercent, "%"),
                new("OpticDistortion", analysis.Optical.IsAvailable ? analysis.Optical.OpticRatioPercent : null, "%"),
                new("DistortionTop", nine.TopPercent, "%"), new("DistortionBottom", nine.BottomPercent, "%"),
                new("DistortionLeft", nine.LeftPercent, "%"), new("DistortionRight", nine.RightPercent, "%"),
                new("KeystoneHoriz", nine.KeystoneHorizontalPercent, "%"), new("KeystoneVert", nine.KeystoneVerticalPercent, "%"),
                new("MaximumTiltDegrees", analysis.Geometry.MaximumTiltDegrees, "°"),
                new("MaximumEdgeLengthDifferencePercent", analysis.Geometry.MaximumEdgeLengthDifferencePercent, "%")
            ];
        }

        internal static string BuildWorkbenchSummary(GridDistortionResult result, GridDistortionAnalysis? analysis)
        {
            List<string> lines = [GridDistortionResultWindow.BuildSummary(result)];
            if (result.Success && analysis != null)
            {
                var tv = analysis.StandardTv;
                var nine = analysis.ReferencePoint9;
                var geometry = analysis.Geometry;
                string optical = analysis.Optical is { IsAvailable: true, OpticRatioPercent: double percent }
                    ? $"{percent:F6}%" : LocalizedText.Get("不可用");
                lines.Add($"{LocalizedText.Get("标准 TV")}   H {tv.HorizontalPercent:F6}%   V {tv.VerticalPercent:F6}%");
                lines.Add($"{LocalizedText.Get("相对光学畸变（未标定）")}   {optical}");
                lines.Add(LocalizedText.Format($"九点畸变   上 {nine.TopPercent:F6}%   下 {nine.BottomPercent:F6}%"));
                lines.Add(LocalizedText.Format($"九点畸变   左 {nine.LeftPercent:F6}%   右 {nine.RightPercent:F6}%"));
                lines.Add($"{LocalizedText.Get("梯形畸变")}   H {nine.KeystoneHorizontalPercent:F6}%   V {nine.KeystoneVerticalPercent:F6}%");
                lines.Add($"{LocalizedText.Get("最大倾斜角")}   {geometry.MaximumTiltDegrees:F6}°");
                lines.Add($"{LocalizedText.Get("最大边长差比例")}   {geometry.MaximumEdgeLengthDifferencePercent:F6}%");
            }
            foreach (var warning in result.Warnings)
                lines.Add(warning == "Non-grid candidates were excluded by topology validation."
                    ? LocalizedText.Get("已根据点阵排列排除阵列外的候选点。") : warning);
            return string.Join(Environment.NewLine, lines);
        }

        internal static void RenderResult(ImageProcessingContext imageContext, DrawEditorContext drawContext, GridDistortionResult result)
        {
            const string tag = AlgorithmResultOverlay.GridDistortionTag;
            AlgorithmResultOverlay.ClearTagged(drawContext, tag);
            double scaleX = LuminousAreaDetector.GetPixelToDipScale(imageContext.Config.GetProperties<double>(ImageViewPropertyKeys.DpiX));
            double scaleY = LuminousAreaDetector.GetPixelToDipScale(imageContext.Config.GetProperties<double>(ImageViewPropertyKeys.DpiY));
            if (!result.Success)
            {
                var detected = result.CandidatePoints.Count > 0
                    ? result.CandidatePoints.Select(p => new Point(p.X * scaleX, p.Y * scaleY))
                    : result.Points.Select(p => new Point(p.X * scaleX, p.Y * scaleY));
                int index = 0;
                foreach (Point point in detected)
                    AlgorithmResultOverlay.AddLabel(drawContext, point, (++index).ToString(), Brushes.Gold, tag);
                return;
            }
            if (result.Metrics == null) return;
            Point Position(GridDistortionPoint point) => new(point.X * scaleX, point.Y * scaleY);
            GridDistortionOverlayRenderer.AppendLines(drawContext,
                result.Points.OrderBy(point => point.Row).ThenBy(point => point.Col).Select(Position).ToArray(),
                result.ExpectedRows, result.ExpectedCols, tag);
            foreach (GridDistortionPoint point in result.Points)
            {
                bool reference = result.ReferencePointIds.Contains(point.Id);
                AlgorithmResultOverlay.AddLabel(drawContext, Position(point), $"{(reference ? "参考 " : string.Empty)}({point.Row + 1},{point.Col + 1})",
                    reference ? Brushes.OrangeRed : Brushes.DeepSkyBlue, tag);
            }
        }
    }

    public sealed class CMGridDistortion : IIEditorToolContextMenu
    {
        internal const string ActionId = "GridDistortionV2";
        private readonly ImageProcessingContext _imageContext;

        public CMGridDistortion(ImageProcessingContext imageContext, DrawEditorContext drawContext) => _imageContext = imageContext;

        public List<MenuItemMetadata> GetContextMenuItems() =>
        [
            new()
            {
                OwnerGuid = AlgorithmMenuGroups.FieldGeometry.Id,
                GuidId = ActionId,
                Order = 2,
                Header = Properties.Resources.Algorithm_GridDistortion + "...",
                Command = new RelayCommand(_ => AnalysisWorkbenchTool.Open(_imageContext, WorkbenchMode.Analysis, ActionId))
            }
        ];
    }

    public sealed class DVCMGridDistortion : IDVContextMenu
    {
        private readonly ImageProcessingContext _imageContext;

        public DVCMGridDistortion(ImageProcessingContext imageContext, DrawEditorContext drawContext, ImageViewConfig config)
            => _imageContext = imageContext;

        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.FieldGeometry;
        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            if (!WorkbenchRegion.TryRectangle(_imageContext, obj, out var bounds, out var scope, requireContained: true)) return [];
            return [WorkbenchRegion.RectangleItem(_imageContext, CMGridDistortion.ActionId, Properties.Resources.Algorithm_GridDistortion + "...", bounds, scope)];
        }
    }
}
