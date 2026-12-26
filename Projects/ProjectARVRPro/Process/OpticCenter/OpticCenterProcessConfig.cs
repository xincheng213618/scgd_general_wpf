using ProjectARVRPro.Process.KeyedResults;
using System.ComponentModel;

namespace ProjectARVRPro.Process.OpticCenter
{
    public class OpticCenterProcessConfig : ProcessConfigBase<OpticCenterRecipeConfig>
    {
        public const string DefaultKey = "Optical_Center";

        [Category("输出配置")]
        [DisplayName("输出 Key")]
        [Description("默认 Optical_Center，留空也按默认值处理，同时写入旧字段和按 Key 分组的结果。多画面可分别填 Optical_Center_G、Optical_Center_R 等。")]
        public string Key { get => _Key; set { _Key = value; OnPropertyChanged(); } }
        private string _Key = DefaultKey;

        [Category("显示配置"), DisplayName("显示格式")]
        public string ShowConfig { get => _format; set { _format = value; OnPropertyChanged(); } }
        private string _format = "F4";

        [Category("显示配置"), DisplayName("单位")]
        [Description("仅设置角度单位标签，不换算数值。留空时沿用原有输出。")]
        public string? Unit { get => _unit; set { _unit = value; OnPropertyChanged(); } }
        private string? _unit;

        public string GetOutputKey() => NormalizeKey(Key);

        internal static string NormalizeKey(string? value)
        {
            string key = KeyedTestResultDictionary.NormalizeKey(value, DefaultKey);
            return KeyedTestResultDictionary.IsKey(key, DefaultKey) ? DefaultKey : key;
        }
    }
}
