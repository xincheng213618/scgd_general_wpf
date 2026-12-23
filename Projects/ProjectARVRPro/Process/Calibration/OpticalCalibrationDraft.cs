using ColorVision.Common.MVVM;
using System.Globalization;

namespace ProjectARVRPro.Process.Calibration;

// 草稿保存原始文本。切换光机时未完成的输入不丢失，也不会改到正在使用的标定。
internal sealed class OpticalCalibrationDraft : ViewModelBase
{
    private readonly OpticalCalibration _original;

    internal OpticalCalibrationDraft(OpticalCalibration? source = null)
    {
        IsNew = source == null;
        _original = source?.Clone() ?? new OpticalCalibration();
        Name = _original.Name;
        Flux = Format(_original.FluxLumens);
        Uniformity = OriginalUniformityText;
        SetPoints(_original.Points);
    }

    internal bool IsNew { get; }
    public string VersionLabel => IsNew ? DisplayText.Get("新增") : $"v{_original.Version}";
    public string Id => _original.Id;
    public string Name { get; set => SetProperty(ref field, value); } = string.Empty;
    public string Flux { get; set; }
    public string Uniformity { get; set; }
    public List<PointRow> Rows { get; private set => SetProperty(ref field, value); } = [];

    internal sealed class PointRow
    {
        public required string Label { get; init; }
        public required string H { get; set; }
        public required string V { get; set; }
        public required string Average { get; set; }
        internal bool Empty => string.IsNullOrWhiteSpace(H) && string.IsNullOrWhiteSpace(V) && string.IsNullOrWhiteSpace(Average);
    }

    internal void SetPoints(IReadOnlyList<OpticalMtfPoint> points)
    {
        string[] positions = ["0F 中心", "0.4F 左上", "0.4F 右上", "0.4F 左下", "0.4F 右下",
            "0.8F 左上", "0.8F 右上", "0.8F 左下", "0.8F 右下"];
        Rows = positions.Select((position, index) =>
        {
            var point = points.ElementAtOrDefault(index);
            return new PointRow
            {
                Label = $"P{index + 1}   {DisplayText.Get(position)}",
                H = Format(point?.H),
                V = Format(point?.V),
                Average = Format(point?.Average)
            };
        }).ToList();
    }

    internal string? Read(out OpticalCalibration profile)
    {
        profile = _original.Clone();
        profile.Name = Name.Trim();
        if (string.IsNullOrWhiteSpace(Flux))
            profile.FluxLumens = null;
        else if (double.TryParse(Flux, NumberStyles.Float, CultureInfo.InvariantCulture, out double flux))
            profile.FluxLumens = flux;
        else
            return DisplayText.Get("请填写积分球光通量（lm）或留空。");

        if (string.IsNullOrWhiteSpace(Uniformity))
            profile.Uniformity = null;
        else if (Uniformity != OriginalUniformityText) // 不因百分数往返产生虚假的标定版本。
        {
            if (!OpticalMtfClipboard.TryRatio(Uniformity, true, out double ratio))
                return DisplayText.Get("光机均匀性须大于 0 且不超过 100%，也可留空。");
            profile.Uniformity = ratio;
        }

        profile.Points.Clear();
        if (Rows.All(row => row.Empty))
            return profile.GetError();
        for (int i = 0; i < Rows.Count; i++)
        {
            var row = Rows[i];
            if (!OpticalMtfClipboard.TryPoint(i, row.H, row.V, row.Average, out var point, out string error))
                return error;
            profile.Points.Add(point);
        }
        return profile.GetError();
    }

    private static string Format(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;
    private string OriginalUniformityText => (_original.Uniformity * 100)?.ToString("G15", CultureInfo.InvariantCulture) ?? string.Empty;
}
