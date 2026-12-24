using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SurfaceDefect;

/// <summary>Compatibility entry for callers using pixel coordinates. Canvas menus already supply DIPs.</summary>
public sealed class SurfaceDefectEditorTool
{
    private readonly ImageProcessingContext _imageContext;

    public SurfaceDefectEditorTool(ImageProcessingContext imageContext, DrawEditorContext drawContext)
    {
        _imageContext = imageContext;
    }

    public void Execute() => AnalysisWorkbenchTool.Open(_imageContext, WorkbenchMode.Analysis, CMSurfaceDefect.ActionId);

    public void Execute(RoiRect roi)
    {
        if (roi.Width <= 0 || roi.Height <= 0) { Execute(); return; }
        if (TransientRoiSelectionSession.CaptureSourceScope(_imageContext) is not { HasPixels: true } scope) return;
        AnalysisWorkbenchTool.Open(_imageContext, WorkbenchMode.Analysis, CMSurfaceDefect.ActionId,
            WorkbenchRegion.Rectangle(WorkbenchRegion.CanvasBounds(roi, scope), scope));
    }
}

public sealed record CMSurfaceDefect(ImageProcessingContext ImageContext, DrawEditorContext DrawContext) : IIEditorToolContextMenu
{
    internal const string ActionId = "SurfaceDefectMura";

    public List<MenuItemMetadata> GetContextMenuItems() =>
    [
        new()
        {
            OwnerGuid = AlgorithmMenuGroups.Defects.Id,
            GuidId = ActionId,
            Order = 1,
            Header = Properties.Resources.Algorithm_SurfaceDefects + "…",
            Command = new RelayCommand(_ => AnalysisWorkbenchTool.Open(ImageContext, WorkbenchMode.Analysis, ActionId))
        }
    ];
}

public sealed class SurfaceDefectIDVContextMenu(ImageProcessingContext imageContext) : IDVContextMenu
{
    public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Defects;
    public Type ContextType => typeof(IRectangle);

    public IEnumerable<MenuItem> GetContextMenuItems(object obj) =>
        WorkbenchDefectEditor.RectangleMenu(imageContext, obj, CMSurfaceDefect.ActionId, Properties.Resources.Algorithm_SurfaceDefects);
}
