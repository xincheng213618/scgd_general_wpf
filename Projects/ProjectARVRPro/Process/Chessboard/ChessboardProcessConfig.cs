using ColorVision.Engine.Media;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.ComponentModel;
using System.Runtime.Serialization;

namespace ProjectARVRPro.Process.Chessboard
{
    public class ChessboardProcessConfig : ProcessConfigBase<ChessboardRecipeConfig>
    {
        public const string DefaultKey = "Chessboard";

        [Category("输出配置"), DisplayName("输出 Key")]
        [Description("留空使用 Chessboard，同时写入原棋盘格结果。多画面请填写不同的 Key，例如 ChessboardNear、ChessboardFar。")]
        public string Key { get => _key ?? DefaultKey; set => SetProperty(ref _key, value); }
        private string? _key;

        [JsonProperty("Name", NullValueHandling = NullValueHandling.Ignore)]
        private string? LegacyName { get; set; }

        [OnDeserialized]
        private void RestoreOutputKey(StreamingContext context)
        {
            if (string.IsNullOrWhiteSpace(_key) && !string.IsNullOrWhiteSpace(LegacyName))
                Key = LegacyName;
            LegacyName = null;
            _legacyCsvScreen = _key == null;
        }

        // Replay unkeyed, pre-upgrade snapshots with their original customer column spelling.
        private bool _legacyCsvScreen;
        internal string GetCsvScreen() => _legacyCsvScreen && _key == null ? "Chessborad" : GetOutputKey();

        public string GetOutputKey()
        {
            string key = KeyedTestResultDictionary.NormalizeKey(Key, DefaultKey);
            return KeyedTestResultDictionary.IsKey(key, DefaultKey) ? DefaultKey : key;
        }

        [Category("棋盘格对比度")]
        [DisplayName("数据库结果名称")]
        [Description("存在名称包含该值的棋盘格对比度数据库结果时沿用原结果；不存在时使用POI本地计算。")]
        public string ChessboardContrastResultName { get => _ChessboardContrastResultName; set { _ChessboardContrastResultName = value; OnPropertyChanged(); } }
        private string _ChessboardContrastResultName = "Chessboard_Contrast";

        [Category("棋盘格对比度")]
        [DisplayName("棋盘格行数")]
        [Description("行数和列数都为0时按POI数量自动推断方阵；矩形棋盘格需同时设置行数和列数。")]
        public int RowCount { get => _RowCount; set { _RowCount = value; OnPropertyChanged(); } }
        private int _RowCount;

        [Category("棋盘格对比度")]
        [DisplayName("棋盘格列数")]
        [Description("行数和列数都为0时按POI数量自动推断方阵；矩形棋盘格需同时设置行数和列数。")]
        public int ColumnCount { get => _ColumnCount; set { _ColumnCount = value; OnPropertyChanged(); } }
        private int _ColumnCount;

        [Category("棋盘格对比度")]
        [DisplayName("左上角颜色")]
        [Description("Auto按两组交替格的平均亮度自动判断黑白；也可手动指定左上角为Black或White。")]
        public ChessboardFirstPointColor FirstPointColor { get => _FirstPointColor; set { _FirstPointColor = value; OnPropertyChanged(); } }
        private ChessboardFirstPointColor _FirstPointColor = ChessboardFirstPointColor.Auto;

        [Category("棋盘格对比度")]
        [DisplayName("杂散光系数")]
        [Description("本地计算时先求暗格平均亮度LD，再使用LD'=LD-LB*a修正均值；单格POI保持原值，默认0表示不补偿。")]
        public double StrayLightCoefficient { get => _StrayLightCoefficient; set { _StrayLightCoefficient = value; OnPropertyChanged(); } }
        private double _StrayLightCoefficient;

        [Category("棋盘格对比度")]
        [DisplayName("允许显示负值修正结果")]
        [Description("启用后，修正后的暗格平均亮度为负数时仍输出暗格均值和棋盘格对比度；等于0时仍无法计算。")]
        public bool AllowNegativeCorrectedDarkLuminance { get => _AllowNegativeCorrectedDarkLuminance; set { _AllowNegativeCorrectedDarkLuminance = value; OnPropertyChanged(); } }
        private bool _AllowNegativeCorrectedDarkLuminance;

        [Category("显示配置"), DisplayName("显示格式")]
        [Description("棋盘格对比度和暗格平均亮度的数值格式。")]
        public string ShowConfig { get; set => SetProperty(ref field, value); } = "F3";

        [Category("显示配置"), DisplayName("单位")]
        [Description("棋盘格对比度的单位，仅用于显示和导出，不改变数值。")]
        public string? Unit { get; set => SetProperty(ref field, value); }

        [Category("显示配置")]
        [DisplayName("显示内容")]
        [Description("选择棋盘格关注点图层显示的字段和小数位；仅影响结果图绘制。")]
        [PropertyEditorType(typeof(CvcieTemplatePropertiesEditor))]
        public string DisplayTemplate { get => _DisplayTemplate; set { _DisplayTemplate = value ?? string.Empty; OnPropertyChanged(); } }
        private string _DisplayTemplate = PoiDisplayTemplateDefaults.Luminance;
    }
}
