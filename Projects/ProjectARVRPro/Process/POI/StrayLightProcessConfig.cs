using ColorVision.Engine.Media;
using System.ComponentModel;

namespace ProjectARVRPro.Process;

public sealed class StrayLightProcessConfig : ProcessConfigBase<StrayLightRecipeConfig>
{
    internal const string PoiNamesDescription = "可编辑列表，也可粘贴用逗号、中文逗号或换行分隔的点位全名。留空时取所选模板的全部点位。";

    private string _mainImageTemplateName = string.Empty;
    private string _mainImagePoiNames = string.Empty;
    private string _backgroundLightTemplateName = string.Empty;
    private string _backgroundLightPoiNames = string.Empty;
    private string _strayLightTemplateName = string.Empty;
    private string _strayLightPoiNames = string.Empty;
    private string _displayTemplate = PoiDisplayTemplateDefaults.Cie;
    private string _showConfig = "F4";
    private string _name = "StrayLight";

    [Category("主像")]
    [DisplayName("POI 模板名称")]
    [Description("填写流程中主像 POI 的模板全名。仅按点位名称分组时可留空。")]
    public string MainImageTemplateName { get => _mainImageTemplateName; set => SetProperty(ref _mainImageTemplateName, value); }

    [Category("主像")]
    [DisplayName("POI 点位名称")]
    [Description(PoiNamesDescription)]
    [PropertyEditorType(typeof(StrayLightPoiNamesPropertiesEditor))]
    public string MainImagePoiNames { get => _mainImagePoiNames; set => SetProperty(ref _mainImagePoiNames, value); }

    [Category("背景光")]
    [DisplayName("POI 模板名称")]
    [Description("填写流程中背景光 POI 的模板全名。背景光模板和点位均留空时按 0 计算。")]
    public string BackgroundLightTemplateName { get => _backgroundLightTemplateName; set => SetProperty(ref _backgroundLightTemplateName, value); }

    [Category("背景光")]
    [DisplayName("POI 点位名称")]
    [Description(PoiNamesDescription + "背景光模板和点位均留空时按 0 计算。")]
    [PropertyEditorType(typeof(StrayLightPoiNamesPropertiesEditor))]
    public string BackgroundLightPoiNames { get => _backgroundLightPoiNames; set => SetProperty(ref _backgroundLightPoiNames, value); }

    [Category("杂散光")]
    [DisplayName("POI 模板名称")]
    [Description("填写流程中杂散光 POI 的模板全名。仅按点位名称分组时可留空。")]
    public string StrayLightTemplateName { get => _strayLightTemplateName; set => SetProperty(ref _strayLightTemplateName, value); }

    [Category("杂散光")]
    [DisplayName("POI 点位名称")]
    [Description(PoiNamesDescription)]
    [PropertyEditorType(typeof(StrayLightPoiNamesPropertiesEditor))]
    public string StrayLightPoiNames { get => _strayLightPoiNames; set => SetProperty(ref _strayLightPoiNames, value); }

    [Category("显示配置")]
    [DisplayName("显示内容")]
    [Description("选择关注点图层显示的字段和小数位。")]
    [PropertyEditorType(typeof(CvcieTemplatePropertiesEditor))]
    public string DisplayTemplate { get => _displayTemplate; set => SetProperty(ref _displayTemplate, value ?? string.Empty); }

    [Category("显示配置")]
    [DisplayName("显示格式")]
    [Description("关注点结果文本的小数格式。")]
    public string ShowConfig { get => _showConfig; set => SetProperty(ref _showConfig, value); }

    [Category("导出配置")]
    [DisplayName("输出 Key 前缀")]
    [Description("三组点位导出名称的共同前缀。")]
    public string Name { get => _name; set => SetProperty(ref _name, value); }

    internal static IEnumerable<string> ParsePoiNames(string? names) =>
        (names ?? string.Empty).Split([',', '，', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);
}
