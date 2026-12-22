using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Linq;
using System.Windows;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>The panel owns this result. Opening or closing a detailed table never owns the canvas overlay.</summary>
internal sealed class AnalysisWorkbenchMeasurement : IDisposable
{
    private readonly AlgorithmResult _result;
    private readonly Func<AlgorithmResult, Window> _create;
    private readonly IDisposable _overlay;
    private Window? _window;

    public AnalysisWorkbenchMeasurement(EditorContext editor, AlgorithmResult result, Func<AlgorithmResult, Window> create)
    {
        _result = result;
        _create = create;
        _overlay = AlgorithmOverlayRenderer.Apply(editor.ProcessingContext, editor.DrawEditorContext, result);
    }

    internal static string Summary(AlgorithmResult result)
    {
        if (TrailingWidthSummary.From(result) is { } widths)
        {
            string heading = widths.Maximum == null
                ? $"{DisplayText.Get("最大拖尾宽度")}  —    {DisplayText.Get("无效方块数")}  {widths.Points.Count(p => p.Width == null)}"
                : $"{DisplayText.Get("最大拖尾宽度")}   {widths.Maximum} px";
            int digits = widths.Maximum?.Length ?? 0;
            var rows = widths.Points.Chunk(widths.Columns).Select(row =>
                string.Join("      ", row.Select(p => p.Width == null
                    ? $"{p.Point}   N/A" : $"{p.Point}   {p.Width.PadLeft(digits, '\u2007')} px")));
            return string.Join(Environment.NewLine, rows.Prepend(heading));
        }
        var metrics = result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements);
        var lines = metrics.Select(m =>
        {
            string label = m.Name switch
            {
                "roi.pixel_count" => DisplayText.Get("有效分析像素数"),
                "roi.bad_pixel_candidate_count" => DisplayText.Get("坏点候选"),
                "profile.sample_count" => DisplayText.Get("采样点数"),
                "profile.path_length_pixels" or "profile.path_length_millimetres" => DisplayText.Get("路径长度"),
                "channel.minimum" => DisplayText.Get("最小值"),
                "channel.maximum" => DisplayText.Get("最大值"),
                "channel.mean" => DisplayText.Get("平均值"),
                _ when m.Name.StartsWith("channel.", StringComparison.Ordinal) || m.Name.StartsWith("profile.", StringComparison.Ordinal)
                    || m.Name.StartsWith("roi.", StringComparison.Ordinal) => "",
                _ => DisplayMetrologyResultWindow.Label(m.Name, result.AlgorithmId)
            };
            string channel = m.Channel is int number ? $"[{number}] " : "";
            return label.Length == 0 ? null : $"{channel}{label}   {m.Value:G8} {m.Unit}".TrimEnd();
        }).OfType<string>().Take(32);
        return string.Join(Environment.NewLine, lines.DefaultIfEmpty(DisplayText.Get("查看详情")));
    }

    public void ShowDetails()
    {
        if (_result.IsDisposed) return;
        if (_window != null)
        {
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
            return;
        }

        // Existing result windows dispose their input. Share immutable bytes, never copy the source frame.
        var copy = new AlgorithmResult
        {
            InvocationId = _result.InvocationId, AlgorithmId = _result.AlgorithmId, AlgorithmVersion = _result.AlgorithmVersion,
            Status = _result.Status, Diagnostics = _result.Diagnostics, Failures = _result.Failures,
            Artifacts = _result.Artifacts.Select(a => a is AlgorithmImageArtifact image
                ? image with { Image = image.Image.RetainReadOnly() } : a).ToArray()
        };
        try
        {
            var detail = _create(copy);
            _window = detail;
            detail.Owner = Application.Current.GetActiveWindow();
            detail.Closed += (_, _) => _window = null;
            detail.Show();
        }
        catch
        {
            _window?.Close();
            _window = null;
            copy.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _overlay.Dispose();
        _result.Dispose();
        _window?.Close();
    }
}
