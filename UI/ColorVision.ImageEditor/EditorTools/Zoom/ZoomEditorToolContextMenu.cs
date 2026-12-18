using ColorVision.UI.Menus;
using ColorVision.ImageEditor.Draw;
using System.Collections.Generic;

namespace ColorVision.ImageEditor.EditorTools.Zoom
{
    public record class ZoomEditorToolContextMenu(DrawEditorContext context) : IIEditorToolContextMenu
    {
        public List<MenuItemMetadata> GetContextMenuItems() =>
        [
            new() { GuidId = "Zoom", Order = 100, Header = Properties.Resources.Zoom, Icon = MenuItemIcon.TryFindResource("DIZoom") },
            new() { OwnerGuid = "Zoom", GuidId = "ZoomIn", Order = 1, Header = Properties.Resources.ZoomIn, Command = context.ZoomInCommand },
            new() { OwnerGuid = "Zoom", GuidId = "ZoomOut", Order = 2, Header = Properties.Resources.ZoomOut, Command = context.ZoomOutCommand },
            new() { OwnerGuid = "Zoom", GuidId = "ZoomUniform", Order = 3, Header = Properties.Resources.ZoomUniform, Command = context.ZoomUniformCommand }
        ];
    }


}
