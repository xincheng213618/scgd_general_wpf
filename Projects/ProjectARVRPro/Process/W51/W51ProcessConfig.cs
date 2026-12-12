#pragma warning disable CA1707
using ProjectARVRPro.Process.KeyedResults;
using System.ComponentModel;

namespace ProjectARVRPro.Process.W51
{
    public class W51ProcessConfig : ProcessConfigBase<W51RecipeConfig>
    {
        public const string DefaultKey = "W51";

        [Category("输出配置")]
        [DisplayName("输出Key")]
        [Description("视场角结果的画面名称，留空使用 W51。W51 和 White 同时更新 W51TestResult 兼容字段。")]
        public string Key { get => _Key; set { _Key = value; OnPropertyChanged(); } }
        private string _Key = DefaultKey;

        public string GetOutputKey() => KeyedTestResultDictionary.NormalizeKey(Key, DefaultKey);

        [Category("显示配置")]
        [DisplayName("绘制FOV")]
        [Description("在 W51 结果图上绘制水平、垂直和对角 FOV；关闭时仅绘制发光区边界。")]
        public bool DrawFovOverlay { get => _DrawFovOverlay; set { _DrawFovOverlay = value; OnPropertyChanged(); } }
        private bool _DrawFovOverlay = true;

    }
}
