using ProjectARVRPro.Process.KeyedResults;
using System.ComponentModel;

namespace ProjectARVRPro.Process.Distortion
{
    public class DistortionProcessConfig : ProcessConfigBase<DistortionRecipeConfig>
    {
        public const string DefaultKey = "Distortion";

        [Category("输出配置"), DisplayName("输出 Key")]
        [Description("默认 Distortion，留空也使用此名称。默认画面同步到 DistortionTestResult 和旧版 TV 畸变字段。多画面请填写不同的 Key。")]
        public string Key { get => _key; set { _key = value; OnPropertyChanged(); } }
        private string _key = DefaultKey;

        public string GetOutputKey() => NormalizeKey(Key);

        internal static string NormalizeKey(string? value)
        {
            string key = KeyedTestResultDictionary.NormalizeKey(value, DefaultKey);
            return KeyedTestResultDictionary.IsKey(key, DefaultKey) ? DefaultKey : key;
        }

        [Category("显示配置"), DisplayName("显示格式")]
        public string ShowConfig { get => _format; set { _format = value; OnPropertyChanged(); } }
        private string _format = "F5";

        [Category("显示配置"), DisplayName("单位")]
        [Description("畸变比例的单位。最大倾斜角固定为 °，最大边长差比例固定为 %。")]
        public string Unit { get => _unit; set { _unit = value; OnPropertyChanged(); } }
        private string _unit = "%";

        [Category("显示配置")]
        [DisplayName("绘制点阵连线")]
        [Description("连接完整有序的 TV 点阵，并绘制四角参考边框。无 TV 点位时不绘图。")]
        public bool DrawGridOverlay { get => _DrawGridOverlay; set { _DrawGridOverlay = value; OnPropertyChanged(); } }
        private bool _DrawGridOverlay = true;
    }
}
