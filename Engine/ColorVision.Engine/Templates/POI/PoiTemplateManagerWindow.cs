using ColorVision.Engine.Templates.Browser;

namespace ColorVision.Engine.Templates.POI;

/// <summary>Compact POI icon tiles; browsing never requests point details for a preview.</summary>
public sealed class PoiTemplateManagerWindow : TemplateBrowserWindow
{
    public PoiTemplateManagerWindow(TemplatePoi template, int selectedIndex = 0)
        : base(template, selectedIndex, new TemplateBrowserOptions("POI", false,
            item => template.Save((TemplateModel<PoiParam>)item))) { }
}
