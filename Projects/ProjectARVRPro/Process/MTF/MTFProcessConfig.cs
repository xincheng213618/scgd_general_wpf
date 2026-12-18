using ColorVision.Common.MVVM;
using ProjectARVRPro.Recipe;
using System.ComponentModel;

namespace ProjectARVRPro.Process.MTF
{
    public enum MtfScale
    {
        [Description("自动")] Auto,
        [Description("比例 (0～1)")] Ratio,
        [Description("百分数 (0～100)")] Percent
    }

    public class MTFRecipeConfig : ViewModelBase, IRecipeConfig
    {
        [Category("上下限配置")]
        [DisplayName("统一上下限")]
        [Description("所有MTF项目使用的统一上下限")]
        public RecipeBase UnifiedRecipe { get => _UnifiedRecipe; set { _UnifiedRecipe = value; OnPropertyChanged(); } }
        private RecipeBase _UnifiedRecipe = new RecipeBase(0.5, 0);
    }

    public class MTFProcessConfig : ProcessConfigBase
    {
        [Category("测量配置")]
        [DisplayName("算法原值单位")]
        [Description("自动读取算法参数。旧服务比率模板缺少 PercentageDisplay 时按百分数读取。无单位信息且超出比例范围时请核对原始值。")]
        public MtfScale InputScale { get => _InputScale; set { _InputScale = value; OnPropertyChanged(); } }
        private MtfScale _InputScale;

        [Category("测量配置")]
        [DisplayName("配方单位")]
        [Description("决定上下限和 B 的单位。自动时任一限值大于 1 按百分数，否则按比例。0.5 表示 50%，如需 0.5% 请明确选择百分数。")]
        public MtfScale RecipeScale { get => _RecipeScale; set { _RecipeScale = value; OnPropertyChanged(); } }
        private MtfScale _RecipeScale;

        [Category("显示配置")]
        [DisplayName("显示格式")]
        [Description("MTF值显示格式")]
        public string ShowConfig { get => _ShowConfig; set { _ShowConfig = value; OnPropertyChanged(); } }
        private string _ShowConfig = "F3";

        [Category("导出配置")]
        [DisplayName("输出Key")]
        [Description("导出CSV时显示的测试画面名称")]
        public string Name { get => _Name; set { _Name = value; OnPropertyChanged(); } }
        private string _Name = "MTF"; 

        [Category("显示配置")]
        [DisplayName("显示单位")]
        [Description("填写 % 时，显示值与标准 CSV 的数值及上下限使用百分数。留空显示比例。")]
        public string Unit { get => _Unit; set { _Unit = value; OnPropertyChanged(); } }
        private string _Unit = "%";


        public MTFRecipeConfig RecipeConfig { get => _RecipeConfig; set { _RecipeConfig = value ?? new(); OnPropertyChanged(); } }
        private MTFRecipeConfig _RecipeConfig = new MTFRecipeConfig();

    }
}
