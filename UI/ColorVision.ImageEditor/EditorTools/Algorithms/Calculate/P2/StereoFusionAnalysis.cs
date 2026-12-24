using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI.Menus;
using System.Collections.Generic;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2
{
    public sealed record CMStereoBinocularLocalAnalysis(
        ImageProcessingContext ImageContext,
        DrawEditorContext DrawContext,
        ImageViewConfig Config) : IIEditorToolContextMenu
    {
        internal const string ActionId = "P2StereoBinocularLocalAnalysis";

        public List<MenuItemMetadata> GetContextMenuItems()
        {
            return new List<MenuItemMetadata>
            {
                new()
                {
                    OwnerGuid = AlgorithmMenuGroups.Stereo.Id,
                    GuidId = ActionId,
                    Order = 1,
                    Header = LocalizedText.Get("双目标定融合..."),
                    Command = new RelayCommand(_ => AnalysisWorkbenchTool.Open(ImageContext, WorkbenchMode.Analysis, ActionId))
                }
            };
        }
    }
}
