using ColorVision.Common.MVVM;
using Newtonsoft.Json;
using ProjectARVRPro.Recipe;
using System.ComponentModel;

namespace ProjectARVRPro.Process.MTF.MTF048;

[ExclusiveRecipeLowerLimit]
public sealed class MTF048RecipeConfig : ViewModelBase, IRecipeConfig
{
    private const string LimitsCategory = "MTF 048 逐点限值（比例，上限填 0 表示不限）";

    [Category(LimitsCategory), DisplayName("1 · 0F 中心")]
    public RecipeBase Point1 { get; set => SetProperty(ref field, value); } = new(0.5, 0);

    [Category(LimitsCategory), DisplayName("2 · 0.4F 左上")]
    public RecipeBase Point2 { get; set => SetProperty(ref field, value); } = new(0.4, 0);

    [Category(LimitsCategory), DisplayName("3 · 0.4F 右上")]
    public RecipeBase Point3 { get; set => SetProperty(ref field, value); } = new(0.4, 0);

    [Category(LimitsCategory), DisplayName("4 · 0.4F 左下")]
    public RecipeBase Point4 { get; set => SetProperty(ref field, value); } = new(0.4, 0);

    [Category(LimitsCategory), DisplayName("5 · 0.4F 右下")]
    public RecipeBase Point5 { get; set => SetProperty(ref field, value); } = new(0.4, 0);

    [Category(LimitsCategory), DisplayName("6 · 0.8F 左上")]
    public RecipeBase Point6 { get; set => SetProperty(ref field, value); } = new(0.3, 0);

    [Category(LimitsCategory), DisplayName("7 · 0.8F 右上")]
    public RecipeBase Point7 { get; set => SetProperty(ref field, value); } = new(0.3, 0);

    [Category(LimitsCategory), DisplayName("8 · 0.8F 左下")]
    public RecipeBase Point8 { get; set => SetProperty(ref field, value); } = new(0.3, 0);

    [Category(LimitsCategory), DisplayName("9 · 0.8F 右下")]
    public RecipeBase Point9 { get; set => SetProperty(ref field, value); } = new(0.3, 0);

    // 1.1.8.154 stored a single lower limit per field. Only write the individual recipes on save.
    [JsonProperty("CenterMin")]
    private double LegacyCenterMin { set => Point1.Min = value; }

    [JsonProperty("Field04Min")]
    private double LegacyField04Min { set => Point2.Min = Point3.Min = Point4.Min = Point5.Min = value; }

    [JsonProperty("Field08Min")]
    private double LegacyField08Min { set => Point6.Min = Point7.Min = Point8.Min = Point9.Min = value; }
}

public sealed class MTF048ProcessConfig : ProcessConfigBase<MTF048RecipeConfig>
{
    [Category("解析配置"), DisplayName("输出 Key"), Description("留空时竖条纹测水平用 MTFH，横条纹测垂直用 MTFV。不同画面请使用不同的 Key。")]
    public string OutputKey { get; set => SetProperty(ref field, value); } = "";

    [Category("解析配置"), DisplayName("算法原值单位")]
    public MtfScale InputScale { get; set => SetProperty(ref field, value); }

    [Category("解析点名"), DisplayName("1 · 0F 中心")]
    public string Key1 { get; set => SetProperty(ref field, value); } = "P_1";

    [Category("解析点名"), DisplayName("2 · 0.4F 左上")]
    public string Key2 { get; set => SetProperty(ref field, value); } = "P_2";

    [Category("解析点名"), DisplayName("3 · 0.4F 右上")]
    public string Key3 { get; set => SetProperty(ref field, value); } = "P_3";

    [Category("解析点名"), DisplayName("4 · 0.4F 左下")]
    public string Key4 { get; set => SetProperty(ref field, value); } = "P_4";

    [Category("解析点名"), DisplayName("5 · 0.4F 右下")]
    public string Key5 { get; set => SetProperty(ref field, value); } = "P_5";

    [Category("解析点名"), DisplayName("6 · 0.8F 左上")]
    public string Key6 { get; set => SetProperty(ref field, value); } = "P_6";

    [Category("解析点名"), DisplayName("7 · 0.8F 右上")]
    public string Key7 { get; set => SetProperty(ref field, value); } = "P_7";

    [Category("解析点名"), DisplayName("8 · 0.8F 左下")]
    public string Key8 { get; set => SetProperty(ref field, value); } = "P_8";

    [Category("解析点名"), DisplayName("9 · 0.8F 右下")]
    public string Key9 { get; set => SetProperty(ref field, value); } = "P_9";

    internal (string Key, RecipeBase Recipe)[] GetPoints() =>
    [
        (Key1, RecipeConfig.Point1),
        (Key2, RecipeConfig.Point2),
        (Key3, RecipeConfig.Point3),
        (Key4, RecipeConfig.Point4),
        (Key5, RecipeConfig.Point5),
        (Key6, RecipeConfig.Point6),
        (Key7, RecipeConfig.Point7),
        (Key8, RecipeConfig.Point8),
        (Key9, RecipeConfig.Point9),
    ];
}
