#pragma warning disable CA1707
using ColorVision.Engine.Media;
using System.ComponentModel;
using ProjectARVRPro.Process.Uniformity;

namespace ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity
{
    public class LuminanceChromaticityProcessConfig : ProcessConfigBase
    {
        [Category("输出配置")]
        [DisplayName("输出Key")]
        [Description("写入亮色度测试结果字典的Key，例如White、Red、Green、Blue")]
        public string Key { get => _Key; set { _Key = value; OnPropertyChanged(); } }
        private string _Key = "White";

        [Category("解析配置")]
        [DisplayName("Center解析Key")]
        [Description("用于解析Center数据的POI名称")]
        public string CenterKey { get => _CenterKey; set { _CenterKey = value; OnPropertyChanged(); } }
        private string _CenterKey = "P_5";

        [Category("显示配置")]
        [DisplayName("显示内容")]
        [Description("选择关注点图层显示的字段和小数位；仅影响结果图绘制。")]
        [PropertyEditorType(typeof(CvcieTemplatePropertiesEditor))]
        public string DisplayTemplate { get => _DisplayTemplate; set { _DisplayTemplate = value ?? string.Empty; OnPropertyChanged(); } }
        private string _DisplayTemplate = PoiDisplayTemplateDefaults.Cie;

        [Category("显示配置")]
        [DisplayName("亮度均匀性格式")]
        [Description("选择百分比或小数显示，并同步结果单位；不改变内部比例数值和Recipe限值。")]
        public UniformityDisplayFormat LuminanceUniformityDisplayFormat { get => _luminanceUniformityDisplayFormat; set { _luminanceUniformityDisplayFormat = value; OnPropertyChanged(); } }
        private UniformityDisplayFormat _luminanceUniformityDisplayFormat = UniformityDisplayFormat.Percentage;

        [Category("显示配置")]
        [DisplayName("色度均匀性格式")]
        [Description("选择百分比或小数显示，并同步结果单位；不改变内部比例数值和Recipe限值。")]
        public UniformityDisplayFormat ColorUniformityDisplayFormat { get => _colorUniformityDisplayFormat; set { _colorUniformityDisplayFormat = value; OnPropertyChanged(); } }
        private UniformityDisplayFormat _colorUniformityDisplayFormat = UniformityDisplayFormat.Decimal;

        [Category("解析配置")]
        [DisplayName("从修正后POI重算均匀性")]
        [Description("关闭时使用原始 POI，开启时使用经过 Recipe 修正的 POI。亮度和色度均匀性均在本地计算。")]
        public bool CalculateUniformityFromCorrectedPoi { get => _CalculateUniformityFromCorrectedPoi; set { _CalculateUniformityFromCorrectedPoi = value; OnPropertyChanged(); } }
        private bool _CalculateUniformityFromCorrectedPoi;

        [Browsable(false)]
        public LuminanceChromaticityRecipeConfig RecipeConfig { get => _RecipeConfig; set { _RecipeConfig = value ?? new(); OnPropertyChanged(); } }
        private LuminanceChromaticityRecipeConfig _RecipeConfig = new();

        public string GetOutputKey() => KeyedTestResultDictionary.NormalizeKey(Key, "White");
    }
}
