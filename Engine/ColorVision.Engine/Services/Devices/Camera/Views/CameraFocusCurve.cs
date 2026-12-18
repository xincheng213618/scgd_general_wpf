using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.ImageEditor.Draw;
using ScottPlot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Views;

internal static class CameraFocusCurve
{
    internal static string Title(string? evaluation)
    {
        string title = EngineLocalization.Get("CameraFocusChart_AutoFocus");
        return string.IsNullOrEmpty(evaluation) ? title : $"{title} · {evaluation}";
    }

    internal static string BestReadout(LocalAutoFocusResult result) => result.VidPosition is double vid
        ? string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("CameraFocusChart_BestWithVid"), result.ResultPosition, result.Score, vid)
        : string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("CameraFocusChart_Best"), result.ResultPosition, result.Score);

    internal static IReadOnlyCollection<KeyValuePair<int, double>> ResultSamples(
        IReadOnlyCollection<KeyValuePair<int, double>> samples, LocalAutoFocusResult? result)
    {
        if (result?.VidPointOverride is not int position || position == result.Position) return samples;
        // The winning fine sample can precede a rejected verification. Do not shift other visits to that coordinate.
        var output = samples.ToArray();
        int winner = Array.FindLastIndex(output, sample => sample.Key == result.Position && sample.Value == result.Score);
        if (winner >= 0) output[winner] = new(position, result.Score);
        return output;
    }

    internal static string CurveReadout(LocalAutoFocusResult result, bool showReadback = false)
    {
        string best = showReadback && result.VidPointOverride == null && result.ActualPosition is int actual && result.VidPosition is double vid
            ? string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("CameraFocusChart_ReadbackWithVid"), actual, result.Score, vid)
            : BestReadout(result);
        if (result.Verification is not { } fit) return best;
        return best + "\n" + string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("CameraFocusChart_FitCheck"),
            fit.Position, fit.PredictedScore, fit.MeasuredScore);
    }

    internal static void ConfigureAxes(Plot chart, bool video)
    {
        string xLabel = EngineLocalization.Get(video ? "CameraFocusChart_Seconds" : "CameraFocusChart_Position");
        string yLabel = EngineLocalization.Get("CameraFocusChart_Score");
        chart.XLabel(xLabel);
        chart.YLabel(yLabel);
        chart.Axes.Bottom.Label.FontName = Fonts.Detect(xLabel);
        chart.Axes.Left.Label.FontName = Fonts.Detect(yLabel);
        chart.Axes.Bottom.Label.FontSize = chart.Axes.Left.Label.FontSize = 12;
    }

    internal static void AddSamples(Plot chart, Coordinates[] samples, bool showMarkers, LocalAutoFocusResult? bestFocus)
    {
        if (samples.Length != 0)
        {
            var curve = chart.Add.Scatter(samples);
            curve.Color = Color.FromHex("#3196CE");
            curve.MarkerSize = showMarkers || samples.Length == 1 ? 4 : 0;
        }
        if (bestFocus?.Verification is { } fit)
            chart.Add.Marker(fit.Position, fit.MeasuredScore, MarkerShape.OpenCircle, 14, Color.FromHex("#008F83"));
        if (bestFocus != null)
            chart.Add.Marker(bestFocus.VidPointOverride ?? bestFocus.Position, bestFocus.Score, MarkerShape.FilledCircle, 9,
                bestFocus.Boundary == FocusBoundary.None ? Colors.Orange : Colors.Red);

        chart.Axes.AutoScale();
    }

    internal static void RenderPng(string path, string deviceCode, string evaluation,
        IEnumerable<KeyValuePair<int, double>> samples, LocalAutoFocusResult bestFocus)
    {
        using var plot = new Plot();
        SpectrumPlotStyle.ApplyTheme(plot, dark: false);
        string heading = $"{Title(evaluation)} · {deviceCode}\n{CurveReadout(bestFocus)}";
        plot.Title(heading, 18);
        plot.Axes.Title.Label.FontName = Fonts.Detect(heading);
        ConfigureAxes(plot, video: false);
        var points = samples.OrderBy(sample => sample.Key).Select(sample => new Coordinates(sample.Key, sample.Value)).ToArray();
        AddSamples(plot, points, showMarkers: true, bestFocus);

        plot.SavePng(path, 1120, 660);
    }
}
