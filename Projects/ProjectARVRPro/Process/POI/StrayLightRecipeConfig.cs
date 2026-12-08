using ColorVision.Common.MVVM;
using System.ComponentModel;

namespace ProjectARVRPro.Process;

public sealed class StrayLightRecipeConfig : ViewModelBase, IRecipeConfig
{
    private double _upperLimitPercent = 0.1;

    [Category("杂散光")]
    [DisplayName("杂散光上限 (%)")]
    [Description("填写正数。0.1 表示 0.1%，等于上限时通过。")]
    public double UpperLimitPercent { get => _upperLimitPercent; set => SetProperty(ref _upperLimitPercent, value); }
}
