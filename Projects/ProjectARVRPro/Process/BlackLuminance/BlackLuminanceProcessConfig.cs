using ColorVision.Common.MVVM;
using ProjectARVRPro.Recipe;
using System.ComponentModel;

namespace ProjectARVRPro.Process.BlackLuminance;

public sealed class BlackLuminanceProcessConfig : ProcessConfigBase<BlackLuminanceRecipeConfig>
{
}

public sealed class BlackLuminanceRecipeConfig : ViewModelBase, IRecipeConfig
{
    private RecipeBase maximumLuminance = new(0, 0);
    private RecipeBase minimumLuminance = new(0, 0);
    private RecipeBase ldark = new(0, 0);

    [Category("黑态亮度"), DisplayName("Maximum Luminance (nit)")]
    public RecipeBase MaximumLuminance { get => maximumLuminance; set { maximumLuminance = value; OnPropertyChanged(); } }

    [Category("黑态亮度"), DisplayName("Minimum Luminance (nit)")]
    public RecipeBase MinimumLuminance { get => minimumLuminance; set { minimumLuminance = value; OnPropertyChanged(); } }

    [Category("黑态亮度"), DisplayName("Ldark 平均亮度 (nit)")]
    [Description("本步骤 POI 实测亮度的算术平均值。狮子 1.0 使用九点 POI 模板。")]
    public RecipeBase Ldark { get => ldark; set { ldark = value; OnPropertyChanged(); } }
}
