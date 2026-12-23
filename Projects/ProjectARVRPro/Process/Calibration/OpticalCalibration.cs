namespace ProjectARVRPro.Process.Calibration;

/// <summary>光机标定。MTF 按 P1…P9 保存，所有比值都按 0…1 存储。</summary>
public sealed class OpticalCalibration
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public double? FluxLumens { get; set; }
    public double? Uniformity { get; set; }
    public List<OpticalMtfPoint> Points { get; set; } = [];

    public OpticalCalibration Clone() => new()
    {
        Id = Id, Name = Name, Version = Version,
        FluxLumens = FluxLumens, Uniformity = Uniformity, Points = [.. Points]
    };

    internal bool HasSameValues(OpticalCalibration previous) =>
        Name == previous.Name && FluxLumens == previous.FluxLumens && Uniformity == previous.Uniformity
        && Points.SequenceEqual(previous.Points);

    public string? GetError()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "请填写光机标定名称。";
        if (string.IsNullOrWhiteSpace(Id) || Version < 1) return "光机标定编号或版本无效。";
        if (FluxLumens is double flux && (!double.IsFinite(flux) || flux <= 0))
            return "积分球光通量必须为大于 0 的有限值。";
        if (Uniformity is double uniformity && !IsRatio(uniformity))
            return "光机均匀性须大于 0 且不超过 100%。";
        if (Points == null || Points.Count is not (0 or 9)) return "请填写完整的 9 组 H、V 基准，或清空整表。";
        if (Points.Count == 0 && FluxLumens == null && Uniformity == null)
            return "请至少填写光通量、均匀性或 MTF 基准中的一项。";
        for (int i = 0; i < Points.Count; i++)
        {
            var point = Points[i];
            if (point == null || !IsRatio(point.H) || !IsRatio(point.V) || point.Average is double average && !IsRatio(average))
                return $"P{i + 1} 的 MTF 基准须大于 0 且不超过 1。";
        }
        return null;

        static bool IsRatio(double value) => value is > 0 and <= 1;
    }
}

public sealed record OpticalMtfPoint(double H, double V, double? Average = null);
