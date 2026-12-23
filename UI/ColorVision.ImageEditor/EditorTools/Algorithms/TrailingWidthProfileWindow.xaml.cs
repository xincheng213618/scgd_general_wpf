using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using ScottPlot;
using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PlotColor = ScottPlot.Color;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

internal partial class TrailingWidthProfileWindow : Window
{
    private sealed record Edge(string Direction, TrailingAxis Axis, bool Vertical, int Low, int High, double Peak)
    {
        public int Width => Math.Abs(High - Low);
        public override string ToString() => $"{DisplayText.Get(Direction)}   {Width} px";
    }

    private readonly CancellationTokenSource _lifetime = new();
    private readonly double _lowRatio, _highRatio;
    private readonly string _signalLabel;
    internal int PointNumber { get; }

    internal TrailingWidthProfileWindow(PointProfileReview review, TrailingWidthMeasurement measurement, int index)
    {
        InitializeComponent();
        this.ApplyCaption();
        var block = measurement.Blocks[index];
        PointNumber = block.Point;
        _lowRatio = measurement.LowRatio;
        _highRatio = measurement.HighRatio;
        _signalLabel = review.SignalLabel;
        Heading.Text = $"{TrailingWidthSummary.PointName(block)} · {_signalLabel}";
        Title = $"{Heading.Text} · {DisplayText.Get("拖尾曲线")}";
        Status.Text = DisplayText.Get("正在读取曲线…");
        ContentRendered += ReadProfiles;
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            ThemeManager.Current.CurrentUIThemeChanged -= ThemeChanged;
        };

        async void ReadProfiles(object? sender, EventArgs args)
        {
            ContentRendered -= ReadProfiles;
            var token = _lifetime.Token;
            try
            {
                var (x, y) = await review.ReadAsync(measurement, index, token);
                token.ThrowIfCancellationRequested();
                Edge[] edges =
                [
                    new("左", x, false, block.Left30X!.Value, block.Left80X!.Value, block.Peak!.Value),
                    new("右", x, false, block.Right30X!.Value, block.Right80X!.Value, block.Peak.Value),
                    new("上", y, true, block.Top30Y!.Value, block.Top80Y!.Value, block.VerticalPeak!.Value),
                    new("下", y, true, block.Bottom30Y!.Value, block.Bottom80Y!.Value, block.VerticalPeak.Value)
                ];
                Directions.ItemsSource = edges;
                Directions.SelectedItem = edges.MaxBy(edge => edge.Width);
                ThemeManager.Current.CurrentUIThemeChanged += ThemeChanged;
                Status.Visibility = Visibility.Collapsed;
                Chart.Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { Status.Text = error.Message; }
        }
    }

    private void DirectionChanged(object sender, SelectionChangedEventArgs e) => ThemeChanged(ThemeManager.Current.CurrentUITheme);

    private void ThemeChanged(Theme theme)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => ThemeChanged(theme));
            return;
        }
        if (_lifetime.IsCancellationRequested || Directions.SelectedItem is not Edge edge) return;
        bool dark = theme == Theme.Dark;
        string axis = edge.Vertical ? "Y" : "X";
        WidthLabel.Text = $"{DisplayText.Get("拖尾宽度")}   {edge.Width} px";
        PeakLabel.Text = $"{DisplayText.Get("峰值")}   {edge.Peak:G6}";

        var plot = Chart.Plot;
        plot.Clear();
        SpectrumPlotStyle.ApplyTheme(plot, dark);
        plot.XLabel(DisplayText.Get(edge.Vertical ? "原图行号 Y (px)" : "原图列号 X (px)"), size: 17);
        plot.YLabel(_signalLabel, size: 17);
        string font = ScottPlot.Fonts.Detect("平均灰度");
        plot.Axes.Bottom.Label.FontName = plot.Axes.Left.Label.FontName = font;
        plot.Axes.Bottom.TickLabelStyle.FontSize = plot.Axes.Left.TickLabelStyle.FontSize = 16;
        plot.Axes.Right.MinimumSize = 32;
        plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
            { IntegerTicksOnly = true, TickDensity = 0.55, LabelFormatter = value => value.ToString("0") };
        plot.Axes.Left.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic { TickDensity = 0.55 };
        int first = edge.Axis.First;
        double[] values = edge.Axis.Samples;
        int left = Math.Min(edge.Low, edge.High), right = Math.Max(edge.Low, edge.High);
        int margin = Math.Max(14, Math.Max(edge.Width, values.Length / 10));
        int start = Math.Max(first, left - margin), end = Math.Min(first + values.Length - 1, right + margin);
        var span = plot.Add.HorizontalSpan(left, right);
        span.FillColor = new PlotColor(55, 136, 204, 32);
        span.LineWidth = 0;
        var trace = plot.Add.Scatter(values.Select((value, i) => new Coordinates(first + i, value)).ToArray());
        trace.Color = PlotColor.FromHex(dark ? "#73BEFF" : "#176FB3");
        trace.LineWidth = 2;
        trace.MarkerSize = 0;
        Mark(LowLabel, "T1", edge.Low, _lowRatio, dark ? "#FFB55E" : "#BC5B0A");
        Mark(HighLabel, "T2", edge.High, _highRatio, dark ? "#55D9A8" : "#087A57");
        var visible = values.Skip(start - first).Take(end - start + 1);
        double peak = Math.Max(edge.Peak, visible.Max());
        plot.Axes.SetLimits(start, end, Math.Min(0, visible.Min() * 1.1), peak * 1.12);
        Chart.Refresh();

        void Mark(TextBlock label, string name, int position, double ratio, string hex)
        {
            var color = PlotColor.FromHex(hex);
            double level = edge.Peak * ratio;
            label.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(color.Red, color.Green, color.Blue));
            label.Text = $"{name}   {ratio * 100:G8}%   {level:G6}   {axis} = {position}";
            plot.Add.HorizontalLine(level, 1.4f, color, LinePattern.Dashed);
            plot.Add.VerticalLine(position, 1.5f, color);
            plot.Add.Marker(position, values[position - first], MarkerShape.FilledCircle, 8, color);
            bool onLeft = edge.Low < edge.High;
            if (ratio == _highRatio && _highRatio - _lowRatio < 0.13) onLeft = !onLeft;
            double inset = (end - start) * 0.02;
            var text = plot.Add.Text($"{name}  {ratio * 100:G6}%", onLeft ? start + inset : end - inset, level);
            text.LabelAlignment = onLeft ? Alignment.LowerLeft : Alignment.LowerRight;
            text.LabelFontColor = color;
            text.LabelFontSize = 16;
            text.LabelBold = true;
            text.LabelBackgroundColor = plot.DataBackground.Color;
        }
    }
}
