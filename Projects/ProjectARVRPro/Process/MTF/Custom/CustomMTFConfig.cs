using ColorVision.Common.MVVM;
using Newtonsoft.Json;
using System.Globalization;

namespace ProjectARVRPro.Process.MTF;

public sealed class CustomMTFConfig : ViewModelBase
{
    public string OutputKey { get; set; } = "MTF_Lion";
    public string ResultClassName { get; set; } = "MTFLionTestResult";
    public string ResultName { get; set; } = string.Empty;
    public string Direction { get; set; } = "HV";

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<CustomMTFField> Fields { get; set; } = CreateFields("Lion");

    internal static List<CustomMTFField> CreateFields(string layout)
    {
        var center = new CustomMTFField { Center = true, Min = .6 };
        static CustomMTFField Corners(decimal radius, double min) => new()
        {
            Radius = radius, LeftUp = true, RightUp = true, RightDown = true, LeftDown = true, Min = min
        };
        return layout switch
        {
            "07" => [center, Corners(.7m, .4)],
            "048" => [center, Corners(.4m, .5), Corners(.8m, .3)],
            "058" => [center, Corners(.5m, .5), Corners(.8m, .3)],
            "0368" => [center, Corners(.3m, .5), Corners(.6m, .4), Corners(.8m, .3)],
            _ => [center,
                new() { Radius = .4m, Left = true, Up = true, Right = true, Down = true, Min = .5 },
                new() { Radius = layout == "Lion" ? .65m : .7m, Left = true, Right = true, Min = .4 },
                Corners(layout == "Lion" ? .8m : .85m, .3)]
        };
    }

    internal IEnumerable<CustomMTFPoint> Points() => Fields.SelectMany(field => field.Points(Direction));
    public IEnumerable<string> GetMetricKeys() => Points().SelectMany(point => Direction.Select(point.Key));

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(OutputKey) || OutputKey.Trim() != OutputKey || OutputKey.Any(char.IsControl))
            throw new InvalidOperationException("请填写画面 Key，首尾不能有空格。");
        if (string.IsNullOrEmpty(ResultClassName) || !char.IsAsciiLetterUpper(ResultClassName[0]) ||
            ResultClassName.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new InvalidOperationException("结果类名须以大写英文字母开头，只能包含字母、数字和下划线。");
        if (Direction is not ("H" or "V" or "HV"))
            throw new InvalidOperationException("请选择 H、V 或 HV。");
        if (Fields is not { Count: > 0 })
            throw new InvalidOperationException("请添加至少一个视场。");
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var points = new HashSet<string>();
        foreach (var field in Fields)
        {
            if (field == null || field.Radius is < 0 or > 1)
                throw new InvalidOperationException("视场范围为 0 至 1。");
            if (field.Mappings == null)
                throw new InvalidOperationException($"{field.Label} 缺少点位映射配置。");
            if (!(field.Min >= 0 && field.Min < field.Max && field.Max <= 1))
                throw new InvalidOperationException($"{field.Label} 的限值需满足 0 ≤ 下限 < 上限 ≤ 1。");
            if (!field.Points(Direction).Any())
                throw new InvalidOperationException($"请为 {field.Label} 选择点位。");
            foreach (var point in field.Points(Direction))
            {
                if ((point.Position == "Center") != (field.Radius == 0))
                    throw new InvalidOperationException("中心只对应 0F，其他点位需使用大于 0 的视场。");
                if (!points.Add(point.DefaultName))
                    throw new InvalidOperationException($"重复点位 {point.DefaultName}，请调整视场或位置。");
                if (!sources.Add(point.Source))
                    throw new InvalidOperationException($"源点名 {point.Source} 重复，请检查点位映射。");
                if (!double.IsFinite(point.K) || !double.IsFinite(point.B))
                    throw new InvalidOperationException($"{point.DefaultName} 的 K 和 B 必须为有限数。");
            }
        }
    }
}

public sealed class CustomMTFField
{
    public decimal Radius { get; set; }
    public bool Center { get; set; }
    public bool Left { get; set; }
    public bool Up { get; set; }
    public bool Right { get; set; }
    public bool Down { get; set; }
    public bool LeftUp { get; set; }
    public bool RightUp { get; set; }
    public bool RightDown { get; set; }
    public bool LeftDown { get; set; }
    public double Min { get; set; } = .3;
    public double Max { get; set; } = 1;
    public Dictionary<string, CustomMTFMapping> Mappings { get; set; } = new();

    internal string Label => Radius.ToString("0.############################", CultureInfo.InvariantCulture) + "F";

    internal IEnumerable<CustomMTFPoint> Points(string direction)
    {
        if (Center) yield return new(this, direction, nameof(Center), 0, 0);
        if (Left) yield return new(this, direction, nameof(Left), -1, 0);
        if (Up) yield return new(this, direction, nameof(Up), 0, -1);
        if (Right) yield return new(this, direction, nameof(Right), 1, 0);
        if (Down) yield return new(this, direction, nameof(Down), 0, 1);
        if (LeftUp) yield return new(this, direction, nameof(LeftUp), -1, -1);
        if (RightUp) yield return new(this, direction, nameof(RightUp), 1, -1);
        if (RightDown) yield return new(this, direction, nameof(RightDown), 1, 1);
        if (LeftDown) yield return new(this, direction, nameof(LeftDown), -1, 1);
    }
}

public sealed class CustomMTFMapping
{
    public string? SourceName { get; set; }
    public double K { get; set; } = 1;
    public double B { get; set; }
}

internal sealed class CustomMTFPoint(CustomMTFField layout, string direction, string position, int x, int y)
{
    public CustomMTFField Field => layout;
    public string Position => position;
    internal int X => x;
    internal int Y => y;
    private string Location => $"{position}_{layout.Label}";
    public string DefaultName => direction == "HV" ? Location : $"{Location}_{direction}";
    private CustomMTFMapping? Mapping => layout.Mappings.GetValueOrDefault(position);
    private CustomMTFMapping Edit => Mapping ?? (layout.Mappings[position] = new());
    public string? SourceName { get => Mapping?.SourceName; set => Edit.SourceName = value?.Trim(); }
    public double K { get => Mapping?.K ?? 1; set => Edit.K = value; }
    public double B { get => Mapping?.B ?? 0; set => Edit.B = value; }
    internal string Source => string.IsNullOrWhiteSpace(SourceName) ? DefaultName : SourceName.Trim();
    internal string Key(char axis) => $"MTF_{axis}_{Location.Replace('.', '_')}";
}
