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

    [Category("黑态亮度"), DisplayName("Maximum Luminance (nit)")]
    public RecipeBase MaximumLuminance { get => maximumLuminance; set { maximumLuminance = value; OnPropertyChanged(); } }

    [Category("黑态亮度"), DisplayName("Minimum Luminance (nit)")]
    public RecipeBase MinimumLuminance { get => minimumLuminance; set { minimumLuminance = value; OnPropertyChanged(); } }
}
