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
        Contrast = Format(_original.ChessboardContrast);
        Rows = _original.Fields.Select((f, i) => new PointRow(f, _original.Points.ElementAtOrDefault(i))).ToList();
    }

    internal bool IsNew { get; }
    public string VersionLabel => IsNew ? DisplayText.Get("新增") : $"v{_original.Version}";
    public string Id => _original.Id;
    public string Name { get; set => SetProperty(ref field, value); } = string.Empty;
    public string Flux { get; set; }
    public string Uniformity { get; set; }
    public string Contrast { get; set; }
    public List<PointRow> Rows { get; private set => SetProperty(ref field, value); } = [];

    internal sealed class PointRow(OpticalMtfField field, OpticalMtfPoint? point = null)
    {
        internal OpticalMtfField Field { get; } = field;
        public string Label => Field.Label;
        public string H { get; set; } = Format(point?.H);
        public string V { get; set; } = Format(point?.V);
        public string Average { get; set; } = Format(point?.Average);
        internal bool Empty => string.IsNullOrWhiteSpace(H) && string.IsNullOrWhiteSpace(V) && string.IsNullOrWhiteSpace(Average);
    }

    internal void SetPoints(IReadOnlyList<OpticalMtfPoint> points) =>
        Rows = Rows.Select((row, i) => new PointRow(row.Field, points.ElementAtOrDefault(i))).ToList();

    internal void RemoveField(PointRow row) => Rows = Rows.Where(r => r != row).ToList();

    internal int AddFields(IEnumerable<OpticalMtfField> fields)
    {
        var added = fields.Except(Rows.Select(row => row.Field)).Select(f => new PointRow(f)).ToArray();
        if (added.Length != 0)
            Rows = Rows.Concat(added).OrderBy(r => r.Field.Radius).ThenBy(r => r.Field.Position).ToList();
        return added.Length;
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

        if (string.IsNullOrWhiteSpace(Contrast))
            profile.ChessboardContrast = null;
        else if (double.TryParse(Contrast, NumberStyles.Float, CultureInfo.InvariantCulture, out double contrast))
            profile.ChessboardContrast = contrast;
        else
            return DisplayText.Get("请填写光机棋盘格对比度或留空。");

        var fields = Rows.Select(row => row.Field).ToList();
        profile.MtfFields = fields.SequenceEqual(OpticalMtfField.Default048) ? null : fields;
        profile.Points.Clear();
        if (Rows.All(row => row.Empty))
            return profile.GetError();
        foreach (var row in Rows)
        {
            if (!OpticalMtfClipboard.TryPoint(row.Label, row.H, row.V, row.Average, out var point, out string error))
                return error;
            profile.Points.Add(point);
        }
        return profile.GetError();
    }

    private static string Format(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;
    private string OriginalUniformityText => (_original.Uniformity * 100)?.ToString("G15", CultureInfo.InvariantCulture) ?? string.Empty;
}
