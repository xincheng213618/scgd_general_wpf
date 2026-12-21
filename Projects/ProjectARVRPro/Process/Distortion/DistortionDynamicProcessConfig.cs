using System.ComponentModel;

namespace ProjectARVRPro.Process.Distortion
{
    public class DistortionDynamicProcessConfig : ProcessConfigBase<DistortionRecipeConfig>
    {
        [Category("显示配置")]
        [DisplayName("显示格式")]
        [Description("畸变结果显示格式")]
        public string ShowConfig { get => _ShowConfig; set { _ShowConfig = value; OnPropertyChanged(); } }
        private string _ShowConfig = "F5";

        [Category("显示配置")]
        [DisplayName("绘制点阵连线")]
        [Description("连接完整有序的 TV 点阵，并绘制四角参考边框。无 TV 点位时不绘图。")]
        public bool DrawGridOverlay { get => _DrawGridOverlay; set { _DrawGridOverlay = value; OnPropertyChanged(); } }
        private bool _DrawGridOverlay = true;

        [Category("导出配置")]
        [DisplayName("输出Key")]
        [Description("导出CSV和DynamicTestResults时显示的测试画面名称")]
        public string Name { get => _Name; set { _Name = value; OnPropertyChanged(); } }
        private string _Name = "Distortion";

        [Category("导出配置")]
        [DisplayName("单位")]
        [Description("原有畸变项的导出单位；最大倾斜角固定为°，最大边长差比例固定为%。")]
        public string Unit { get => _Unit; set { _Unit = value; OnPropertyChanged(); } }
        private string _Unit = "%";
    }
}
