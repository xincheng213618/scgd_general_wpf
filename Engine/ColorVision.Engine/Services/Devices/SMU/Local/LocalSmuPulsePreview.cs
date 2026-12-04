using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace ColorVision.Engine.Services.Devices.SMU.Local;

internal sealed class LocalSmuPulsePreview : FrameworkElement
{
    private record struct Shape(SmuWaveform Waveform, SmuOperation Operation, SmuSweep Sweep, double Source, bool Voltage,
        double Start, double Stop, int Count, string Values, double Bias, double Width, double Period, double SamplingDelay);

    private Shape? shape;
    private double[] values = [];

    internal LocalSmuPulsePreview() => MinHeight = 210;

    internal void Update(LocalSmuSettings settings, bool usesSamplingDelay)
    {
        var input = new Shape(settings.Waveform, settings.Operation, settings.Sweep, settings.SourceValue, settings.IsSourceV,
            settings.Start, settings.Stop, settings.Points, settings.Values, settings.Bias, settings.PulseWidth, settings.PulsePeriod,
            usesSamplingDelay ? settings.PulseMeasureDelay : double.NaN);
        if (shape == input) return;
        shape = input;
        try
        {
            bool missingList = input.Sweep is SmuSweep.List or SmuSweep.SourceMemory && string.IsNullOrWhiteSpace(input.Values);
            values = !missingList && settings.Points is >= 1 and <= 100000 ? settings.SourceValues() : [];
            if (values.Take(2).Any(value => !double.IsFinite(value) || Math.Abs(value) >= 1e36)) values = [];
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            values = [];
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (shape is not { } input || ActualWidth < 140 || ActualHeight < 128) return;
        Brush foreground = TryFindResource("GlobalTextBrush") as Brush ?? SystemColors.ControlTextBrush;
        Brush accent = TryFindResource("PrimaryBrush") as Brush ?? SystemColors.HighlightBrush;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var font = new Typeface("Segoe UI");
        void Text(string text, double x, double y) => drawingContext.DrawText(
            new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, font, 12, foreground, dpi), new Point(x, y));

        bool pulse = input.Waveform == SmuWaveform.Pulse;
        const int shownPulses = 2;
        string caption = EngineLocalization.Get("设定示意 · 非实测");
        if (pulse && values.Length > shownPulses) caption += " · " + EngineLocalization.Get("显示前两个脉冲");
        if (!pulse && values.Length > 1) caption += " · " + EngineLocalization.Get("显示首个设定值");
        Text(caption, 14, 12);
        if (values.Length == 0 || input.Operation == SmuOperation.MeasureOnly) return;
        if (pulse && (!double.IsFinite(input.Width) || !double.IsFinite(input.Period) || !double.IsFinite(input.Bias)
            || input.Width <= 0 || input.Period <= input.Width)) return;

        var peaks = values.AsSpan(0, Math.Min(values.Length, pulse ? shownPulses : 1));
        double baseline = pulse ? input.Bias : 0;
        double min = Math.Min(baseline, peaks[0]), max = Math.Max(baseline, peaks[0]);
        if (peaks.Length == 2)
        {
            min = Math.Min(min, peaks[1]);
            max = Math.Max(max, peaks[1]);
        }
        double left = 22, right = ActualWidth - 22, top = 70, bottom = Math.Min(ActualHeight - 50, 231);
        double Y(double level) => min == max ? (top + bottom) / 2 : bottom - (level - min) / (max - min) * (bottom - top);
        var trace = new Pen(accent, 2);
        var axis = new Pen(foreground, 1) { DashStyle = DashStyles.Dot };
        string unit = input.Voltage ? "V" : "mA";
        string levelText = pulse ? $"{EngineLocalization.Get("峰值")} {peaks[0]:G5} {unit}" : $"{peaks[0]:G5} {unit}";
        if (pulse) levelText += $"    {EngineLocalization.Get("基线")} {baseline:G5} {unit}";
        Text(levelText, 14, 37);
        drawingContext.DrawLine(axis, new Point(left, Y(baseline)), new Point(right, Y(baseline)));

        if (!pulse)
        {
            drawingContext.DrawLine(trace, new Point(left, Y(0)), new Point(left, Y(peaks[0])));
            drawingContext.DrawLine(trace, new Point(left, Y(peaks[0])), new Point(right, Y(peaks[0])));
            return;
        }

        double origin = left + 9;
        double extent = (peaks.Length - 1) * input.Period + input.Width + (input.Period - input.Width) * 0.35;
        if (!double.IsFinite(extent)) return;
        double X(double ms) => origin + ms / extent * (right - origin);
        double yBaseline = Y(baseline), lastX = left;
        bool showSample = input.Operation != SmuOperation.SourceOnly && input.SamplingDelay >= 0 && input.SamplingDelay < input.Width;
        for (int index = 0; index < peaks.Length; index++)
        {
            double start = index * input.Period;
            double x0 = X(start), x1 = X(start + input.Width), y = Y(peaks[index]);
            drawingContext.DrawLine(trace, new Point(lastX, yBaseline), new Point(x0, yBaseline));
            drawingContext.DrawLine(trace, new Point(x0, yBaseline), new Point(x0, y));
            drawingContext.DrawLine(trace, new Point(x0, y), new Point(x1, y));
            drawingContext.DrawLine(trace, new Point(x1, y), new Point(x1, yBaseline));
            if (showSample) drawingContext.DrawEllipse(foreground, null, new Point(X(start + input.SamplingDelay), y), 3, 3);
            lastX = x1;
        }
        drawingContext.DrawLine(trace, new Point(lastX, yBaseline), new Point(right, yBaseline));
        Text($"{EngineLocalization.Get("脉宽（ms）")} {input.Width:G6}    {EngineLocalization.Get("周期（ms）")} {input.Period:G6}", 14, bottom + 12);
        if (showSample) Text($"● {EngineLocalization.Get("采样起点")} +{input.SamplingDelay:G6} ms", 14, bottom + 29);
    }
}
