using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System.Globalization;

namespace ProjectARVRPro.Process.Calibration;

/// <summary>光机标定。旧版完整九行按 048 默认顺序读取，自定义布局按视场和方位匹配。</summary>
public sealed class OpticalCalibration
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public double? FluxLumens { get; set; }
    public double? Uniformity { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public double? ChessboardContrast { get; set; }
    public List<OpticalMtfPoint> Points { get; set; } = [];
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    internal List<OpticalMtfField>? MtfFields { get; set; }

    internal IReadOnlyList<OpticalMtfField> Fields => MtfFields ?? OpticalMtfField.Default048;

    internal OpticalMtfPoint? FindReference(OpticalMtfField field)
    {
        for (int i = 0; i < Points.Count; i++)
            if (Fields[i] == field) return Points[i];
        return null;
    }

    public OpticalCalibration Clone() => new()
    {
        Id = Id, Name = Name, Version = Version,
        FluxLumens = FluxLumens, Uniformity = Uniformity, ChessboardContrast = ChessboardContrast,
        Points = [.. Points], MtfFields = MtfFields == null ? null : [.. MtfFields]
    };

    internal bool HasSameValues(OpticalCalibration previous) =>
        Name == previous.Name && FluxLumens == previous.FluxLumens && Uniformity == previous.Uniformity
        && ChessboardContrast == previous.ChessboardContrast
        && Fields.SequenceEqual(previous.Fields) && Points.SequenceEqual(previous.Points);

    public string? GetError()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "请填写光机标定名称。";
        if (string.IsNullOrWhiteSpace(Id) || Version < 1) return "光机标定编号或版本无效。";
        if (FluxLumens is double flux && (!double.IsFinite(flux) || flux <= 0))
            return "积分球光通量必须为大于 0 的有限值。";
        if (Uniformity is double uniformity && !IsRatio(uniformity))
            return "光机均匀性须大于 0 且不超过 100%。";
        if (ChessboardContrast is double contrast && (!double.IsFinite(contrast) || contrast <= 0 || !double.IsFinite(1 / contrast)))
            return "光机棋盘格对比度须为大于 0 的有限数值。";
        if (MtfFields != null && (MtfFields.Any(f => !f.IsValid) || MtfFields.Distinct().Count() != MtfFields.Count))
            return "MTF 视场或方位无效，请检查是否重复。";
        if (Points == null || Points.Count != 0 && Points.Count != Fields.Count)
            return "MTF 基准与视场数量不一致，请检查标定。";
        if (Points.Count == 0 && FluxLumens == null && Uniformity == null && ChessboardContrast == null)
            return "请至少填写光通量、均匀性、棋盘格对比度或 MTF 基准中的一项。";
        for (int i = 0; i < Points.Count; i++)
        {
            var point = Points[i];
            if (point == null || !IsRatio(point.H) || !IsRatio(point.V) || point.Average is double average && !IsRatio(average))
                return $"{Fields[i].Label} 的 MTF 基准须大于 0 且不超过 1。";
        }
        return null;

        static bool IsRatio(double value) => value is > 0 and <= 1;
    }
}

public sealed record OpticalMtfPoint(double H, double V, double? Average = null);

[JsonConverter(typeof(StringEnumConverter))]
internal enum MtfPosition { Center, LeftUp, RightUp, LeftDown, RightDown }

internal readonly record struct OpticalMtfField(
    [property: JsonRequired] decimal Radius, [property: JsonRequired] MtfPosition Position)
{
    internal static readonly IReadOnlyList<OpticalMtfField> Default048 =
        [new(0, MtfPosition.Center), .. Corners(0.4m), .. Corners(0.8m)];

    internal static OpticalMtfField[] Corners(decimal radius) =>
        [new(radius, MtfPosition.LeftUp), new(radius, MtfPosition.RightUp),
         new(radius, MtfPosition.LeftDown), new(radius, MtfPosition.RightDown)];

    internal bool IsValid => Radius is >= 0 and <= 1 && Enum.IsDefined(Position)
        && (Radius == 0) == (Position == MtfPosition.Center);

    internal string Label => Radius.ToString("G29", CultureInfo.InvariantCulture) + "F " + DisplayText.Get(Position switch
    {
        MtfPosition.Center => "中心", MtfPosition.LeftUp => "左上", MtfPosition.RightUp => "右上",
        MtfPosition.LeftDown => "左下", MtfPosition.RightDown => "右下", _ => "未知"
    });
}
