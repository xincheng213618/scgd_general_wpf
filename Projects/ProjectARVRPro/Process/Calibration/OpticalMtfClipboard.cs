using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace ProjectARVRPro.Process.Calibration;

/// <summary>Excel 的制表符文本。先完整校验再替换编辑区，禁止按行部分覆盖。</summary>
internal static class OpticalMtfClipboard
{
    private enum Column { Unknown, Point, H, V, Average }

    internal static bool TryParse(string text, bool percent, IReadOnlyList<OpticalMtfField> fields,
        out List<OpticalMtfPoint> points, out string error)
    {
        points = [];
        int count = fields.Count;
        error = count == 0 ? DisplayText.Get("请先添加视场。")
            : DisplayText.Format($"请按当前视场复制 {count} 行 H、V 和可选平均值，可带表头或转置粘贴。");
        if (count == 0 || string.IsNullOrWhiteSpace(text) || text.Length > 16384)
            return false;

        string[][] cells = text.ReplaceLineEndings("\n").Trim('\n').Split('\n')
            .Select(line => line.Split('\t', StringSplitOptions.TrimEntries)).ToArray();
        int width = cells[0].Length;
        if (cells.Any(row => row.Length != width))
            return false;
        bool Fits(int rows, int columns) => (rows == count || rows == count + 1) && columns is >= 2 and <= 4;
        // 短表两种方向可能同时成立，优先识别 H、V 表头，无表头时按行粘贴。
        if (Fits(width, cells.Length) && (!Fits(cells.Length, width) ||
            width == count + 1 && cells.Any(r => GetColumn(r[0]) == Column.H) && cells.Any(r => GetColumn(r[0]) == Column.V)))
            cells = Enumerable.Range(0, width).Select(i => cells.Select(row => row[i]).ToArray()).ToArray();
        if (!Fits(cells.Length, cells[0].Length))
            return false;

        string[]? header = cells.Length == count + 1 ? cells[0] : null;
        if (header != null)
            cells = cells[1..];
        Column[] columns = header?.Select(GetColumn).ToArray() ?? InferColumns(cells);
        int h = Array.IndexOf(columns, Column.H);
        int v = Array.IndexOf(columns, Column.V);
        int avg = Array.IndexOf(columns, Column.Average);
        int id = Array.IndexOf(columns, Column.Point);
        if (h < 0 || v < 0 || columns.Contains(Column.Unknown) || columns.Distinct().Count() != columns.Length)
        {
            error = DisplayText.Get("表头须有 H 和 V，可另加点号、平均值。请检查方向和重复列。");
            return false;
        }

        bool IsPercent(int column) => percent || header != null && column >= 0 && header[column].IndexOfAny(['%', '％']) >= 0;
        var ordered = new OpticalMtfPoint[count];
        for (int i = 0; i < count; i++)
        {
            string[] row = cells[i];
            int index = id == -1 ? i : FindField(row[id], fields);
            if (index < 0 || ordered[index] != null)
            {
                error = DisplayText.Get("视场重复或与当前布局不一致。请核对视场，或按表格顺序只粘贴 H、V 列。");
                return false;
            }
            if (!TryPoint(fields[index].Label, row[h], row[v], avg < 0 ? string.Empty : row[avg], out var point, out error,
                IsPercent(h), IsPercent(v), IsPercent(avg)))
                return false;
            ordered[index] = point;
        }
        points = [.. ordered];
        error = string.Empty;
        return true;
    }

    internal static bool TryPoint(string label, string h, string v, string average, [NotNullWhen(true)] out OpticalMtfPoint? point,
        out string error, bool hPercent = false, bool vPercent = false, bool avgPercent = false)
    {
        point = null;
        if (!TryRatio(h, hPercent, out double horizontal) || !TryRatio(v, vPercent, out double vertical))
        {
            error = DisplayText.Format($"{label} 的 H、V 须大于 0 且不超过 1。不测该视场时请移除该行。");
            return false;
        }
        double? avg = null;
        if (!string.IsNullOrWhiteSpace(average))
        {
            if (!TryRatio(average, avgPercent, out double value))
            {
                error = DisplayText.Format($"{label} 的平均值须大于 0 且不超过 1，也可留空。");
                return false;
            }
            avg = value;
        }
        point = new(horizontal, vertical, avg);
        error = string.Empty;
        return true;
    }

    private static Column[] InferColumns(string[][] rows)
    {
        if (rows[0].Length == 2)
            return [Column.H, Column.V];
        if (rows[0].Length == 4)
            return [Column.Point, Column.H, Column.V, Column.Average];
        // 三列也可能是完整的 H、V、平均值，H 全部等于 1 时不能误判为点号。
        bool hasLabels = rows.Any(row => row[0].StartsWith("P", StringComparison.OrdinalIgnoreCase) || row[0].Contains('F', StringComparison.OrdinalIgnoreCase))
            || rows.All(row => GetPointIndex(row[0]) >= 0) && rows.Any(row => GetPointIndex(row[0]) > 0);
        return hasLabels ? [Column.Point, Column.H, Column.V] : [Column.H, Column.V, Column.Average];
    }

    private static int FindField(string value, IReadOnlyList<OpticalMtfField> fields)
    {
        // 旧 Excel 点号始终对应原始 048 方位，删行后不重新编号。
        int index = GetPointIndex(value);
        string label = value.Replace(" ", "");
        for (int i = 0; i < fields.Count; i++)
            if (index >= 0 ? fields[i] == OpticalMtfField.Default048[index]
                : label.Equals(fields[i].Label.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    private static int GetPointIndex(string value)
    {
        if (value.StartsWith("P_", StringComparison.OrdinalIgnoreCase))
            value = value[2..];
        else if (value.StartsWith("P", StringComparison.OrdinalIgnoreCase))
            value = value[1..];
        if (value.Length == 2 && value[0] == '0')
            value = value[1..];
        return value.Length == 1 && value[0] is >= '1' and <= '9' ? value[0] - '1' : -1;
    }

    private static Column GetColumn(string value)
    {
        string key = string.Concat(value.ToUpperInvariant().Where(char.IsLetterOrDigit));
        if (key.StartsWith("MTF", StringComparison.Ordinal))
            key = key[3..];
        return key switch
        {
            "H" or "HORIZONTAL" or "水平" or "水平值" or "竖线" or "竖条纹" => Column.H,
            "V" or "VERTICAL" or "垂直" or "垂直值" or "横线" or "横条纹" => Column.V,
            "AVG" or "AVERAGE" or "MEAN" or "平均" or "平均值" or "均值" => Column.Average,
            "" or "P" or "POI" or "POINT" or "ID" or "NO" or "序号" or "点位" or "编号" or "点号" or "方向" or "测点" or "视场" => Column.Point,
            _ => Column.Unknown,
        };
    }

    internal static bool TryRatio(string text, bool percent, out double value)
    {
        text = text.Trim();
        bool suffix = text.EndsWith('%') || text.EndsWith('％');
        if (!double.TryParse(suffix ? text[..^1] : text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return false;
        if (suffix || percent)
            value /= 100;
        return value is > 0 and <= 1 && double.IsFinite(1 / value);
    }
}
