using ColorVision.Common.MVVM;
using System.ComponentModel;
using ProjectARVRPro.Process.KeyedResults;

namespace ProjectARVRPro.Process.MTF.MTFHV0478_5;

public sealed class MTFHV0478_5ProcessConfig : ViewModelBase
{
    private const string DefaultOutputKey = "MTFHV0478_5";
    private string _resultName = string.Empty;
    private string _outputKey = DefaultOutputKey;
    private MTFHV0478_5RecipeConfig _recipeConfig = new();

    [Browsable(false)]
    public MTFHV0478_5RecipeConfig RecipeConfig { get => _recipeConfig; set => SetProperty(ref _recipeConfig, value ?? new()); }

    [Category("解析配置")]
    [DisplayName("MTF 结果名称")]
    [Description("可填写 MTF 节点的结果名称。留空时自动查找当前批次中含 SZ 图卡点位的唯一 MTF 2.0 结果。")]
    public string ResultName { get => _resultName; set => SetProperty(ref _resultName, value); }

    [Category("导出配置")]
    [DisplayName("输出 Key")]
    [Description("SZ CSV 和标准 CSV 中的测试画面名称。同一 SZ 一键流程组内，每个启用的 MTFHV 0478_5 步骤需填写不同的 Key。")]
    public string OutputKey { get => _outputKey; set => SetProperty(ref _outputKey, value); }

    internal string GetOutputKey() => KeyedTestResultDictionary.NormalizeKey(OutputKey, DefaultOutputKey);
}

public sealed class MTFHV0478_5RecipeConfig : ViewModelBase, IRecipeConfig
{
    private double _centerMin = 0.6;
    private double _field04Min = 0.5;
    private double _field07Min = 0.4;
    private double _field085Min = 0.3;
    private double _upperLimit = 1;

    [Category("MTF 视场限值")]
    [DisplayName("0F 下限")]
    [Description("中心点的 H 和 V 都须大于此值。限值使用 0–1 比例。")]
    public double CenterMin { get => _centerMin; set => SetProperty(ref _centerMin, value); }

    [Category("MTF 视场限值")]
    [DisplayName("0.4F 下限")]
    [Description("上下左右四个点的 H 和 V 都须大于此值。")]
    public double Field04Min { get => _field04Min; set => SetProperty(ref _field04Min, value); }

    [Category("MTF 视场限值")]
    [DisplayName("0.7F 下限")]
    [Description("左右两个点的 H 和 V 都须大于此值。")]
    public double Field07Min { get => _field07Min; set => SetProperty(ref _field07Min, value); }

    [Category("MTF 视场限值")]
    [DisplayName("0.85F 下限")]
    [Description("四角点的 H 和 V 都须大于此值。")]
    public double Field085Min { get => _field085Min; set => SetProperty(ref _field085Min, value); }

    [Category("MTF 视场限值")]
    [DisplayName("各视场上限")]
    [Description("所有点的 H 和 V 都须小于此值。上限不得超过 1。")]
    public double UpperLimit { get => _upperLimit; set => SetProperty(ref _upperLimit, value); }
}
