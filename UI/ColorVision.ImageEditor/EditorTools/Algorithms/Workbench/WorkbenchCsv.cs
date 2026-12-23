using ColorVision.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.Output;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;

namespace ColorVision.ImageEditor;

/// <summary>One independent image measurement per table. No recipe limits or pass/fail decisions.</summary>
internal sealed record WorkbenchCsv(string Screen, string? ImageFile, DateTime MeasuredAt, IReadOnlyList<AnalysisWorkbenchMetric> Metrics)
{
    internal static AnalysisWorkbenchMetric[] Collect(AlgorithmResult result)
    {
        var metrics = result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements).Select(m =>
        {
            string name = m.Channel is int channel ? $"{m.Name}[{channel}]" : m.Name;
            if (m.Qualifiers is { Count: > 0 })
                name += "[" + string.Join(",", m.Qualifiers.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}")) + "]";
            return new AnalysisWorkbenchMetric(name, m.Value, m.Unit ?? "");
        }).ToList();
        if (TrailingWidthSummary.From(result) is { } widths)
        {
            metrics.Add(new("low_ratio", widths.Measurement.LowRatio));
            metrics.Add(new("high_ratio", widths.Measurement.HighRatio));
            foreach (var block in widths.Measurement.Blocks)
            {
                string point = TrailingWidthSummary.PointName(block);
                metrics.Add(new($"{point}.top_px", block.TopPx, "px"));
                metrics.Add(new($"{point}.bottom_px", block.BottomPx, "px"));
                metrics.Add(new($"{point}.left_px", block.LeftPx, "px"));
                metrics.Add(new($"{point}.right_px", block.RightPx, "px"));
            }
        }
        return metrics.ToArray();
    }

    internal void Save(Window? owner)
    {
        var dialog = new SaveFileDialog
        {
            Title = DisplayText.Get("导出 CSV"),
            Filter = "CSV (*.csv)|*.csv",
            DefaultExt = ".csv",
            FileName = $"{Path.GetFileNameWithoutExtension(ImageFile) ?? "Image"}_{Screen}_{MeasuredAt:yyyyMMdd_HHmmss}.csv"
        };
        try
        {
            if (dialog.ShowDialog(owner) == true) Write(dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, DisplayText.Get("导出失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal void Write(string path)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path) ?? "", $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(true)))
            {
                writer.WriteLine("Test_Screen,Test_item,Test_Value,unit,ImageFile,MeasuredAt");
                string source = Text(Path.GetFileName(ImageFile));
                string time = MeasuredAt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                foreach (var item in Metrics)
                {
                    string value = item.Value is double number && double.IsFinite(number)
                        ? number.ToString("R", CultureInfo.InvariantCulture) : "";
                    writer.WriteLine(string.Join(",", Text(Screen), Text(item.Name), value, Text(item.Unit), source, time));
                }
            }
            StagedFilePublication.Commit([new(temporary, path)], overwrite: true, default);
        }
        finally { File.Delete(temporary); }
    }

    private static string Text(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // Excel should treat file names and labels as text, including formula-like names.
        if (text.TrimStart() is ['=', ..] or ['+', ..] or ['-', ..] or ['@', ..]) text = "'" + text;
        return text.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }
}
