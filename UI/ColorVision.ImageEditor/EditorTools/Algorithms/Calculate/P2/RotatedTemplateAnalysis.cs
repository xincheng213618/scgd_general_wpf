using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2
{
    public sealed record CMRotatedTemplateLocalAnalysis(
        ImageProcessingContext ImageContext,
        DrawEditorContext DrawContext,
        ImageViewConfig Config) : IIEditorToolContextMenu
    {
        internal const string ActionId = "P2RotatedTemplateLocalAnalysis";

        public List<MenuItemMetadata> GetContextMenuItems()
        {
            RelayCommand command = new(_ => AnalysisWorkbenchTool.Open(ImageContext, WorkbenchMode.Analysis, ActionId));
            return new List<MenuItemMetadata>
            {
                new()
                {
                    OwnerGuid = AlgorithmMenuGroups.Localization.Id,
                    GuidId = ActionId,
                    Order = 4,
                    Header = ColorVision.ImageEditor.Properties.Resources.Algorithm_RotatedTemplate + "...",
                    Command = command
                }
            };
        }
    }

    public sealed class RotatedTemplateLocalAnalysisIDVContextMenu : IDVContextMenu
    {
        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Localization;

        private readonly ImageProcessingContext _imageContext;
        private readonly DrawEditorContext _drawContext;

        public RotatedTemplateLocalAnalysisIDVContextMenu(
            ImageProcessingContext imageContext,
            DrawEditorContext drawContext,
            ImageViewConfig config)
        {
            _imageContext = imageContext;
            _drawContext = drawContext;
        }

        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            using ImageFrameLease? lease = _imageContext.AcquireImageFrame();
            if (lease == null || !WorkbenchRegion.TryRoundedRectangle(_imageContext, obj, out var roi, out var scope) ||
                lease.Revision != scope.SourceRevision)
            {
                return Array.Empty<MenuItem>();
            }

            MenuItem setTemplate = new() { Header = LocalizedText.Get("设为旋转匹配模板") };
            setTemplate.Click += (_, _) =>
            {
                if (TransientRoiSelectionSession.IsSourceScopeCurrent(_imageContext, scope)) SetTemplate(roi);
            };
            var matchInRoi = WorkbenchRegion.RectangleItem(_imageContext, CMRotatedTemplateLocalAnalysis.ActionId,
                LocalizedText.Get("在此 ROI 执行旋转模板匹配"), WorkbenchRegion.CanvasBounds(roi, scope), scope);
            return new[] { setTemplate, matchInRoi };
        }

        private void SetTemplate(RoiRect roi)
        {
            try
            {
                using ImageFrameLease lease = _imageContext.AcquireImageFrame() ?? throw new InvalidOperationException("没有可用源图像。");
                TemplateMatchingImage template = TemplateMatchingImage.Capture(lease.Image, roi);
                RotatedTemplateSession session = RotatedTemplateSessionStore.Get(_drawContext);
                session.SetTemplate(template, roi);
                MessageBox.Show(
                    LocalizedText.Format($"模板已设置：{template.Width} x {template.Height}\n{session.Description}"),
                    ColorVision.ImageEditor.Properties.Resources.Algorithm_RotatedTemplate,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, LocalizedText.Get("设置模板失败"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    internal sealed class RotatedTemplateSession
    {
        public TemplateMatchingImage? Template { get; private set; }

        public string Description { get; private set; } = string.Empty;
        internal event EventHandler? TemplateChanged;

        internal void SetTemplate(TemplateMatchingImage template, RoiRect roi)
        {
            Template = template;
            Description = $"当前图像 ROI: {P2RoiHelper.Describe(roi)}";
            TemplateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal static class RotatedTemplateSessionStore
    {
        private static readonly ConditionalWeakTable<DrawEditorContext, RotatedTemplateSession> Sessions = new();

        public static RotatedTemplateSession Get(DrawEditorContext context) => Sessions.GetValue(context, _ => new RotatedTemplateSession());
    }

    internal static class RotatedTemplateLocalAnalysis
    {
        internal static async Task<TemplateMatchingResult> MatchAsync(ImageProcessingContext image, long revision,
            TemplateMatchingDocument snapshot, RoiRect region)
        {
            using var lease = image.AcquireImageFrame() ?? throw new InvalidOperationException(LocalizedText.Get("没有可用源图像。"));
            if (lease.Revision != revision)
                throw new InvalidOperationException(LocalizedText.Get("计算期间源图已变化，结果已丢弃。"));
            var result = await Task.Run(() => TemplateMatching.Run(lease.Image, snapshot, region));
            if (!image.IsCurrentImageRevision(revision))
                throw new InvalidOperationException(LocalizedText.Get("计算期间源图已变化，结果已丢弃。"));
            return result;
        }
    }
}
