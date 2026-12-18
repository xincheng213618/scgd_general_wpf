using ScottPlot;
using ScottPlot.DataSources;
using ScottPlot.Plottables;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace ColorVision.ImageEditor.Draw;

/// <summary>Read-only input for one displayed spectrum. The owner increments Revision on regeneration.</summary>
public readonly record struct SpectrumPlotData(
    float[] Samples, float Start, float Interval, float Scale, bool FluxMode, int Revision = 0)
{
    public static string AbsoluteUnit(bool fluxMode) => fluxMode ? "W/nm" : "W/(sr·m²·nm)";

    public Scatter CreateCurve(bool absolute)
    {
        double[] x = new double[Samples.Length], y = new double[Samples.Length];
        for (int i = 0; i < Samples.Length; ++i)
        {
            x[i] = Start + (double)Interval * i;
            y[i] = absolute ? Samples[i] * Scale : Samples[i];
        }
        return new Scatter(new ScatterSourceDoubleArray(x, y))
        {
            Color = Color.FromColor(System.Drawing.Color.DarkGoldenrod), LineWidth = 1, MarkerSize = 0,
            LegendText = string.Empty, MarkerShape = MarkerShape.None
        };
    }
}

/// <summary>Each view owns its curves. Results and history queries never create ScottPlot objects.</summary>
public sealed class SpectrumPlotSeries<T> where T : class
{
    private sealed class Entry
    {
        public SpectrumPlotData Data;
        public bool Absolute;
        public Scatter? Curve;
    }

    private readonly ConditionalWeakTable<T, Entry> cache = new();
    private Plot? activePlot;

    public void Clear()
    {
        activePlot?.Clear();
        activePlot = null;
        cache.Clear();
    }

    /// <returns>Number of rows with incompatible absolute units omitted from this comparison.</returns>
    public int Draw(Plot plot, T selected, IEnumerable<T>? compare, Func<T, SpectrumPlotData> read,
        bool absolute, Color color, Func<double, Color>? fill, float lineWidth = 1, float highlightWidth = 3)
    {
        if (activePlot != plot) Clear();
        activePlot = plot;
        plot.Clear();
        var data = read(selected);
        if (data.Samples is not { Length: > 0 }) return 0;
        int skipped = 0;
        if (compare != null)
        {
            foreach (T other in compare)
            {
                if (ReferenceEquals(other, selected)) continue;
                var row = read(other);
                if (row.Samples is not { Length: > 0 }) continue;
                if (absolute && data.FluxMode != row.FluxMode) { ++skipped; continue; }
                var curve = GetCurve(other, row, absolute);
                curve.Color = Color.FromColor(System.Drawing.Color.DarkGoldenrod);
                curve.LineWidth = 1;
                plot.PlottableList.Add(curve);
            }
        }

        var current = GetCurve(selected, data, absolute);
        if (compare == null && fill != null) SpectrumPlotStyle.AddFill(plot, current, fill);
        current.Color = compare == null ? color : Colors.Red;
        current.LineWidth = compare == null ? lineWidth : highlightWidth;
        plot.PlottableList.Add(current);
        if (absolute) plot.Axes.AutoScaleY();
        else plot.Axes.SetLimitsY(-0.05, 1.05);
        return skipped;
    }

    private Scatter GetCurve(T owner, SpectrumPlotData data, bool absolute)
    {
        var entry = cache.GetValue(owner, static _ => new Entry());
        if (entry.Curve == null || entry.Data != data || entry.Absolute != absolute)
        {
            entry.Data = data;
            entry.Absolute = absolute;
            entry.Curve = data.CreateCurve(absolute);
        }
        return entry.Curve;
    }
}
