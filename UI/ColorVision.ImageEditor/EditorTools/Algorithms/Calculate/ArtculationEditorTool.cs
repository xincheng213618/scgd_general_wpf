using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate
{
    public class ArtculationConfig
    {
        public FocusAlgorithm FocusAlgorithm { get; set; } = FocusAlgorithm.VarianceOfLaplacian;
    }

    public class DVRectangleDVContextMenu(ImageProcessingContext imageContext) : IDVContextMenu
    {
        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.ImageQuality;
        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            if (!WorkbenchRegion.TryRectangle(imageContext, obj, out var bounds, out var scope)) return [];
            return [WorkbenchRegion.RectangleItem(imageContext, ArtculationEditorTool.ActionId, Properties.Resources.Artculation_MenuHeader, bounds, scope)];
        }
    }

    public class ArtculationEditorTool
    {
        internal const string ActionId = "Artculation";
        private readonly ImageProcessingContext _image;

        public ArtculationEditorTool(ImageProcessingContext image)
        {
            _image = image;
        }

        public void Execute() => AnalysisWorkbenchTool.Open(_image, WorkbenchMode.Analysis, ActionId);

        internal async Task ExecuteAsync(ArtculationConfig config, AnalysisWorkbenchReport report, RoiRect? roi = null)
        {
            var lease = _image.AcquireImageFrame();
            if (lease == null) return;
            long revision = lease.Revision;
            try
            {
                double value;
                var algorithm = config.FocusAlgorithm;
                using (lease)
                {
                    if (roi is { } area && (area.X < 0 || area.Y < 0 || area.Width <= 0 || area.Height <= 0 ||
                        area.X > lease.Width - area.Width || area.Y > lease.Height - area.Height))
                        throw new ArgumentException(DisplayText.Get("所选 ROI 与当前图像没有有效交集。"));
                    LocalAlgorithmPreferences.Current.Commit(config);
                    value = await Task.Run(() => OpenCVMediaHelper.M_CalArtculation(lease.Image, algorithm, roi.GetValueOrDefault()));
                }
                if (!_image.IsCurrentImageRevision(revision)) return;
                string text = $"{Properties.Resources.Artculation_ResultMsg} {value}";
                report(text, false, metrics: [new(algorithm.ToString(), value)]);
            }
            catch (Exception error)
            {
                if (!_image.IsCurrentImageRevision(revision)) return;
                report(error.Message, true);
            }
        }
    }
}
