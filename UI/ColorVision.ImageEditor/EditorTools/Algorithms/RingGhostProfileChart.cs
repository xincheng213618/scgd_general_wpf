using ColorVision.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using ScottPlot;
using ScottPlot.WPF;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using Orientation = System.Windows.Controls.Orientation;
using PlotColor = ScottPlot.Color;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

internal static class RingGhostProfileChart
{
    private static readonly PlotColor MedianColor = PlotColor.FromHex("#3788CC");
    private static readonly PlotColor PrimaryColor = new(55, 136, 204, 54);
    private static readonly PlotColor CandidateColor = PlotColor.FromHex("#BC6A1C");
    private static readonly PlotColor CandidateBandColor = new(188, 106, 28, 36);
    private static readonly PlotColor AlignedColor = PlotColor.FromHex("#D97A2B");
    private static readonly PlotColor LightCandidateLabel = PlotColor.FromHex("#A75215");
    private static readonly PlotColor DarkCandidateLabel = PlotColor.FromHex("#E59C56");

    private sealed record RingPosition(string Label, double Radius, double Inner, double Outer, bool Estimated, Coordinates[]? AlignedCurve);

    internal static FrameworkElement? Create(AlgorithmResult result)
    {
        var profile = result.GetArtifact<AlgorithmTableArtifact>("ring-radial-profile");
        double primaryRadius = result.Artifacts.OfType<AlgorithmMeasurementArtifact>()
            .SelectMany(artifact => artifact.Measurements)
            .FirstOrDefault(metric => metric.Name == "ring_primary_radius")?.Value ?? 0;
        if (profile == null || !double.IsFinite(primaryRadius) || primaryRadius <= 0) return null;

        JsonElement details = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")?.Data ?? default;
        (double signalScale, string signalAxisKey, bool hasLuminance) = ResolveSignalScale(details);

        var samples = new List<Coordinates>(profile.Rows.Count);
        foreach (var row in profile.Rows)
        {
            if (!TryNumber(row, "半径_px", out double radius) || radius < 0) continue;
            double normalizedRadius = radius / primaryRadius;
            if (!double.IsFinite(normalizedRadius) || (samples.Count > 0 && normalizedRadius <= samples[^1].X)) continue;
            double signal = TryNumber(row, "圆周中位信号", out double median) && median >= 0
                ? median * signalScale : double.NaN;
            samples.Add(new Coordinates(normalizedRadius, signal));
        }
        if (samples.Count < 2 || samples.Count(sample => double.IsFinite(sample.Y)) < 2) return null;

        Coordinates[] data = samples.ToArray();
        double fullEnd = data[^1].X;
        double primaryInner = Ratio(details, "primaryInnerRadius", primaryRadius, fallback: 1);
        double primaryOuter = Ratio(details, "primaryOuterRadius", primaryRadius, fallback: 1);
        var rings = ReadPositions(result, primaryRadius, fullEnd, signalScale, hasLuminance);

        // Keep the main-ring shoulder out of the weak-signal scale while showing any accepted band beyond the default view.
        double innerStart = Math.Min(.15, rings.Select(ring => ring.Inner - .035).DefaultIfEmpty(.15).Min());
        double innerEnd = Math.Max(.85, rings.Select(ring => ring.Outer + .035).DefaultIfEmpty(.85).Max());
        innerStart = Math.Max(data[0].X, innerStart);
        innerEnd = Math.Min(Math.Min(fullEnd, primaryInner), innerEnd);

        var full = CreatePlot("全径向曲线", signalAxisKey, data, data[0].X, fullEnd, rings, primaryInner, primaryOuter, showAligned: false);
        var charts = new UniformGrid { Rows = 1, Columns = 2 };
        charts.Children.Add(full);
        if (innerEnd > innerStart && data.Count(sample => sample.X >= innerStart && sample.X <= innerEnd && double.IsFinite(sample.Y)) >= 2)
        {
            var inner = CreatePlot("内环放大", signalAxisKey, data, innerStart, innerEnd, rings, primaryInner, primaryOuter, showAligned: true);
            charts.Children.Add(inner);
            charts.SizeChanged += (_, e) =>
            {
                int columns = e.NewSize.Width < 690 ? 1 : 2;
                if (charts.Columns == columns) return;
                charts.Columns = columns;
                charts.Rows = 3 - columns;
                full.Height = inner.Height = columns == 1 ? 265 : 345;
            };
        }
        else charts.Columns = 1;

        var legend = new WrapPanel { Margin = new Thickness(6, 2, 6, 6) };
        AddLegendItem(legend, MedianColor, "圆周中位信号");
        if (rings.Any(ring => ring.AlignedCurve is { Length: > 1 }))
            AddLegendItem(legend, AlignedColor, "偏心对齐信号", dashed: true);
        if (primaryOuter > primaryInner) AddLegendItem(legend, PrimaryColor, "主环测量带", band: true);
        if (rings.Any(ring => ring.Outer > ring.Inner)) AddLegendItem(legend, CandidateBandColor, "鬼影测量带", band: true);
        if (rings.Count > 0) AddLegendItem(legend, CandidateColor, "鬼影环位置", dashed: true);
        if (rings.Any(ring => ring.Estimated)) AddLegendItem(legend, CandidateColor, "弱环估计", dashed: true, dotted: true);

        var content = new DockPanel();
        DockPanel.SetDock(legend, Dock.Top);
        content.Children.Add(legend);
        content.Children.Add(charts);
        return content;
    }

    private static (double Scale, string AxisKey, bool HasLuminance) ResolveSignalScale(JsonElement details)
    {
        string unit = details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("signalUnit", out var unitElem) && unitElem.ValueKind == JsonValueKind.String
            ? unitElem.GetString() ?? "" : "";
        double scale = details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("signalScale", out var scaleElem) && scaleElem.ValueKind == JsonValueKind.Number
            && scaleElem.TryGetDouble(out double parsed) && double.IsFinite(parsed) && parsed > 0
            ? parsed : ushort.MaxValue;
        return unit switch
        {
            "luminance" => (1.0, "亮度信号 (CIE)", true),
            "relative-signal" => (1.0, "相对信号", false),
            "code-8bit" => (byte.MaxValue, "信号码值 (8-bit)", false),
            _ => (scale, "信号码值 (16-bit)", false),
        };
    }

    private static WpfPlot CreatePlot(string title, string signalAxisKey, Coordinates[] data, double start, double end,
        IReadOnlyList<RingPosition> rings, double primaryInner, double primaryOuter, bool showAligned)
    {
        var control = new WpfPlot { Height = 345, Margin = new Thickness(3) };
        control.UserInputProcessor.Disable();
        string titleText = LocalizedText.Get(title);
        string radiusText = LocalizedText.Get("相对主环半径");
        string signalText = LocalizedText.Get(signalAxisKey);
        AutomationProperties.SetName(control, titleText);
        AutomationProperties.SetHelpText(control, $"{radiusText} / {signalText}");

        var plot = control.Plot;
        string font = ScottPlot.Fonts.Detect("相对主环半径");
        plot.Title(titleText, size: 17);
        plot.XLabel(radiusText, size: 13);
        plot.YLabel(signalText, size: 13);
        plot.Axes.Title.Label.FontName = font;
        plot.Axes.Bottom.Label.FontName = font;
        plot.Axes.Left.Label.FontName = font;
        plot.Axes.Left.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
        {
            LabelFormatter = value => value.ToString(value >= 1000 ? "N0" : "G5", CultureInfo.CurrentCulture),
        };

        if (primaryOuter > primaryInner && start < primaryOuter && end > primaryInner)
        {
            var band = plot.Add.HorizontalSpan(primaryInner, primaryOuter);
            band.FillColor = PrimaryColor;
            band.LineWidth = 0;
        }

        foreach (var ring in rings.Where(ring => ring.Outer > ring.Inner && ring.Outer > start && ring.Inner < end))
        {
            var ghostBand = plot.Add.HorizontalSpan(Math.Max(start, ring.Inner), Math.Min(end, ring.Outer));
            ghostBand.FillColor = CandidateBandColor;
            ghostBand.LineWidth = 0;
        }

        double peak = data.Where(point => point.X >= start && point.X <= end && double.IsFinite(point.Y))
            .Select(point => point.Y).DefaultIfEmpty(0).Max();
        if (showAligned)
        {
            foreach (var ring in rings)
            {
                if (ring.AlignedCurve is not { Length: > 1 } aligned) continue;
                double alignedPeak = aligned.Where(point => point.X >= start && point.X <= end && double.IsFinite(point.Y))
                    .Select(point => point.Y).DefaultIfEmpty(0).Max();
                peak = Math.Max(peak, alignedPeak);
            }
        }
        double high = peak > 0 ? peak * 1.24 : 1;
        var trace = plot.Add.Scatter(data);
        trace.Color = MedianColor;
        trace.LineWidth = 2;
        trace.MarkerSize = 0;

        if (showAligned)
        {
            foreach (var ring in rings)
            {
                if (ring.AlignedCurve is not { Length: > 1 } aligned) continue;
                var clipped = aligned.Where(point => point.X >= start && point.X <= end).ToArray();
                if (clipped.Length < 2) continue;
                var alignedTrace = plot.Add.Scatter(clipped);
                alignedTrace.Color = AlignedColor;
                alignedTrace.LineWidth = 1.6f;
                alignedTrace.LinePattern = LinePattern.Dashed;
                alignedTrace.MarkerSize = 0;
            }
        }

        double lastLabel = double.NegativeInfinity;
        int labelLane = 0;
        foreach (var ring in rings.Where(ring => ring.Radius > start && ring.Radius < end).OrderBy(ring => ring.Radius))
        {
            plot.Add.VerticalLine(ring.Radius, 1.3f, CandidateColor, ring.Estimated ? LinePattern.Dotted : LinePattern.Dashed);
            labelLane = ring.Radius - lastLabel < (end - start) * .12 ? (labelLane + 1) % 2 : 0;
            double labelRadius = Math.Clamp(ring.Radius, start + (end - start) * .045, end - (end - start) * .045);
            var label = plot.Add.Text(ring.Label, labelRadius, high * (labelLane == 0 ? .97 : .87));
            label.LabelAlignment = Alignment.UpperCenter;
            label.LabelFontColor = LightCandidateLabel;
            label.LabelBold = true;
            lastLabel = ring.Radius;
        }

        plot.Axes.SetLimits(start, end, 0, high);

        void ApplyPlotTheme(Theme theme)
        {
            if (!control.Dispatcher.CheckAccess())
            {
                _ = control.Dispatcher.BeginInvoke(() => ApplyPlotTheme(theme));
                return;
            }
            bool dark = theme == Theme.Dark;
            SpectrumPlotStyle.ApplyTheme(plot, dark);
            foreach (var label in plot.GetPlottables<ScottPlot.Plottables.Text>())
                label.LabelFontColor = dark ? DarkCandidateLabel : LightCandidateLabel;
            control.Refresh();
        }

        bool subscribed = false;
        control.Loaded += (_, _) =>
        {
            if (!subscribed)
            {
                ThemeManager.Current.CurrentUIThemeChanged += ApplyPlotTheme;
                subscribed = true;
            }
            ApplyPlotTheme(ThemeManager.Current.CurrentUITheme);
        };
        control.Unloaded += (_, _) =>
        {
            if (!subscribed) return;
            ThemeManager.Current.CurrentUIThemeChanged -= ApplyPlotTheme;
            subscribed = false;
        };
        return control;
    }

    private static List<RingPosition> ReadPositions(AlgorithmResult result, double primaryRadius, double fullEnd, double signalScale, bool hasLuminance)
    {
        var candidates = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates");
        var rings = new List<RingPosition>();
        if (candidates == null) return rings;

        var alignedByKey = new Dictionary<string, List<Coordinates>>(StringComparer.Ordinal);
        if (result.GetArtifact<AlgorithmTableArtifact>("ring-aligned-profiles") is { } alignedTable)
        {
            foreach (var row in alignedTable.Rows)
            {
                if (!row.TryGetValue("候选", out var keyElem) || keyElem.ValueKind != JsonValueKind.String) continue;
                string? key = keyElem.GetString();
                if (string.IsNullOrEmpty(key) || !TryNumber(row, "半径_px", out double rPx)
                    || !TryNumber(row, "对齐中位信号", out double val) || val < 0) continue;
                double normR = rPx / primaryRadius;
                if (!double.IsFinite(normR) || normR <= 0 || normR >= fullEnd) continue;
                if (!alignedByKey.TryGetValue(key, out var list))
                    alignedByKey[key] = list = new List<Coordinates>();
                if (list.Count == 0 || normR > list[^1].X)
                    list.Add(new Coordinates(normR, val * signalScale));
            }
        }

        for (int index = 0; index < candidates.Rows.Count; index++)
        {
            var row = candidates.Rows[index];
            if (!TryNumber(row, "环半径_px", out double pixels)) continue;
            double radius = pixels / primaryRadius;
            if (radius <= 0 || radius >= fullEnd) continue;
            double inner = TryNumber(row, "内边界_px", out double innerPx) ? Math.Clamp(innerPx / primaryRadius, 0, radius) : radius;
            double outer = TryNumber(row, "外边界_px", out double outerPx) ? Math.Clamp(outerPx / primaryRadius, radius, fullEnd) : radius;
            string? orderKey = TryNumber(row, "阶次", out double order) && order is 1 or 2
                ? (order == 1 ? "GMR1" : "GMR2") : null;
            string label = hasLuminance && orderKey != null ? orderKey : ((char)('A' + index)).ToString();
            bool estimated = row.TryGetValue("弱环估计", out var estimation) && estimation.ValueKind == JsonValueKind.True;
            // Previously saved relative results keyed their aligned curves by order, even for uncalibrated data.
            if (!alignedByKey.TryGetValue(label, out var pts) && orderKey != null)
                alignedByKey.TryGetValue(orderKey, out pts);
            Coordinates[]? alignedCurve = pts is { Count: >= 2 } ? pts.ToArray() : null;
            rings.Add(new RingPosition(label, radius, inner, outer, estimated, alignedCurve));
        }
        return rings;
    }

    private static double Ratio(JsonElement details, string name, double primaryRadius, double fallback)
    {
        if (details.ValueKind != JsonValueKind.Object || !details.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number)) return fallback;
        double ratio = number / primaryRadius;
        return double.IsFinite(ratio) && ratio > 0 ? ratio : fallback;
    }

    private static bool TryNumber(IReadOnlyDictionary<string, JsonElement> row, string name, out double number)
    {
        number = 0;
        return row.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out number) && double.IsFinite(number);
    }

    private static void AddLegendItem(WrapPanel legend, PlotColor color, string text, bool band = false, bool dashed = false, bool dotted = false)
    {
        byte alpha = band ? (byte)Math.Max((int)color.A, 130) : color.A;
        var sample = new System.Windows.Shapes.Line
        {
            X2 = 22,
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, color.R, color.G, color.B)),
            StrokeThickness = band ? 9 : 2,
            StrokeDashArray = dashed ? (dotted ? [1, 2] : [3, 2]) : null,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
        };
        var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 3) };
        item.Children.Add(sample);
        item.Children.Add(new TextBlock { Text = LocalizedText.Get(text), VerticalAlignment = VerticalAlignment.Center });
        legend.Children.Add(item);
    }
}
