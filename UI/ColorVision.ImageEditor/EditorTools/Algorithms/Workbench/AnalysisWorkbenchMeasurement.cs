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
            var measurement = widths.Measurement;
            if (measurement.UsePoi)
            {
                string thresholds = $"POI   {measurement.LowRatio:0.####%}–{measurement.HighRatio:0.####%}   (px)";
                var points = measurement.Blocks.Select(b => $"{TrailingWidthSummary.PointName(b)}   " +
                    DisplayText.Format($"上 {b.TopPx?.ToString() ?? "N/A"}   下 {b.BottomPx?.ToString() ?? "N/A"}   左 {b.LeftPx?.ToString() ?? "N/A"}   右 {b.RightPx?.ToString() ?? "N/A"}"));
                return string.Join(Environment.NewLine, points.Prepend(thresholds));
            }
            string heading = widths.Maximum == null
                ? $"{DisplayText.Get("最大拖尾宽度")}  —    {DisplayText.Get("无效方块数")}  {measurement.Blocks.Count(p => p.MaxPx == null)}"
                : $"{DisplayText.Get("最大拖尾宽度")}   {widths.Maximum} px";
            int digits = widths.Maximum?.Length ?? 0;
            var rows = measurement.Blocks.Chunk(measurement.Columns).Select(row =>
                string.Join("      ", row.Select(b => b.MaxPx is int width
                    ? $"P{b.Point}   {width.ToString().PadLeft(digits, '\u2007')} px" : $"P{b.Point}   N/A")));
            return string.Join(Environment.NewLine, rows.Prepend(heading));
        }
        var metrics = result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements);
        if (result.AlgorithmId == DisplayMetrologyIds.RgbCrossRegistration)
        {
            // Lead with the measured separation. Counts and diagnostics remain available below and in the export.
            metrics = metrics.OrderBy(m => m.Name switch
            {
                "maximum_cross_edge_separation" => 0,
                "overall_threshold_result" => 1,
                "configured_edge_separation_limit" => 2,
                "maximum_r_to_g_edge_offset" or "maximum_b_to_g_edge_offset" => 3,
                _ => 4
            });
        }
        var lines = metrics.Select(m =>
        {
            if (m.Name == "overall_threshold_result") return $"{DisplayText.Get("十字总体判定")}   {(m.Value == 1 ? "OK" : "NG")}";
            string label = m.Name switch
            {
                "threshold_configured" => "",
                "roi.pixel_count" => DisplayText.Get("有效分析像素数"),
                "roi.bad_pixel_candidate_count" => DisplayText.Get("坏点候选"),
                "profile.sample_count" => DisplayText.Get("采样点数"),
                "profile.path_length_pixels" or "profile.path_length_millimetres" => DisplayText.Get("路径长度"),
                "comparison.mse" => "MSE",
                "comparison.rmse" => "RMSE",
                "comparison.ssim" => "SSIM",
                "comparison.psnr_db" => "PSNR",
                "comparison.max_abs_difference" => DisplayText.Get("最大绝对差"),
                "registration.match_count" => DisplayText.Get("匹配点数"),
                "registration.inlier_count" => DisplayText.Get("内点数"),
                "registration.geometric_rmse" => DisplayText.Get("几何 RMSE"),
                "registration.photometric_rmse" => DisplayText.Get("光度 RMSE"),
                "registration.confidence" => DisplayText.Get("置信度"),
                _ when m.Name.StartsWith("comparison.", StringComparison.Ordinal)
                    || m.Name.StartsWith("registration.", StringComparison.Ordinal) => "",
                "channel.minimum" => DisplayText.Get("最小值"),
                "channel.maximum" => DisplayText.Get("最大值"),
                "channel.mean" => DisplayText.Get("平均值"),
                _ when m.Name.StartsWith("channel.", StringComparison.Ordinal) || m.Name.StartsWith("profile.", StringComparison.Ordinal)
                    || m.Name.StartsWith("roi.", StringComparison.Ordinal) => "",
                _ => DisplayMetrologyResultWindow.Label(m.Name, result.AlgorithmId)
            };
            string channel = m.Channel is int number ? $"[{number}] " : "";
            string? unit = m.Unit switch
            {
                "ratio" or "heuristic-ratio" or "count" or "pixels" => "",
                "relative-signal" => DisplayText.Get("相对信号"),
                _ => m.Unit
            };
            return label.Length == 0 ? null : $"{channel}{label}   {m.Value:G8} {unit}".TrimEnd();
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
            var owner = AlgorithmAnalysisWindowOwner.Capture().Current;
            var detail = _create(copy);
            _window = detail;
            detail.Owner = owner;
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
