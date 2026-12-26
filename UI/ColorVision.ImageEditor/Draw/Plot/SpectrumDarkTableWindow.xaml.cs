using ColorVision.Themes;
using ScottPlot;
using ScottPlot.Plottables;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using static ColorVision.ImageEditor.DisplayText;
using PlotColor = ScottPlot.Color;

namespace ColorVision.ImageEditor.Draw;

/// <summary>Displays one connection's saved dark data. A true dialog result asks the owner to clear that snapshot.</summary>
public partial class SpectrumDarkTableWindow : Window
{
    private sealed class Row
    {
        public string Source { get; }
        public float Time { get; }
        public ReadOnlyMemory<float> Samples { get; }
        public double Mean { get; }
        public float Peak { get; }

        public Row(string source, float time, ReadOnlyMemory<float> samples)
        {
            Source = source;
            Time = time;
            Samples = samples;
            double sum = 0;
            float peak = float.MinValue;
            foreach (float value in samples.Span)
            {
                sum += value;
                peak = Math.Max(value, peak);
            }
            Mean = sum / samples.Length;
            Peak = peak;
        }
    }

    private readonly string? serialNumber;
    private readonly Row? measured;
    private readonly Row[] adaptive;
    private VerticalLine? cursor;
    private PlotColor primary, secondary;
    private bool Trending => TrendMode.IsChecked == true;

    public SpectrumDarkTableWindow(string? serialNumber,
        (float IntegralTime, int NumberOfAverage, ReadOnlyMemory<float> Samples)? measuredDark,
        IEnumerable<(float IntegrationTimeMs, ReadOnlyMemory<float> Samples)>? adaptiveRows,
        bool measuredLoadFailed, bool tableLoadFailed)
    {
        this.serialNumber = serialNumber;
        InitializeComponent();
        this.ApplyCaption();
        Title += serialNumber == null ? "   ·   " + Get("仅当前连接") : $"   ·   SN {serialNumber}";
        if (serialNumber == null) ClearButton.ToolTip = Get("仅当前连接");
        if (measuredDark is { } dark)
        {
            measured = new Row(Get("实采"), dark.IntegralTime, dark.Samples);
            Measured.Text = Format($"{dark.IntegralTime} ms · 平均 {dark.NumberOfAverage} 次 · {dark.Samples.Length} 个采样点");
            Overlay.Content = Format($"叠加实采 {dark.IntegralTime} ms");
        }
        else Measured.Text = Get(measuredLoadFailed ? "读取失败" : "未采集");

        string adaptiveLabel = Get("自适应");
        adaptive = adaptiveRows?.Select(r => new Row(adaptiveLabel, r.IntegrationTimeMs, r.Samples)).ToArray() ?? [];
        Adaptive.Text = adaptive.Length > 0
            ? Format($"{adaptive[0].Time}–{adaptive[^1].Time} ms · 共 {adaptive.Length} 组")
            : Get(tableLoadFailed ? "读取失败" : "未建表");

        if (measured == null && adaptive.Length == 0)
        {
            ContentArea.Visibility = Visibility.Collapsed;
            ClearButton.IsEnabled = measuredLoadFailed || tableLoadFailed;
            MinHeight = 0;
            MinWidth = 440;
            Width = 540;
            SizeToContent = SizeToContent.Height;
            return;
        }

        if (adaptive.Length == 0)
        {
            Rows.Visibility = Splitter.Visibility = Modes.Visibility = Visibility.Collapsed;
            Grid.SetColumn(PlotPanel, 0);
            Grid.SetColumnSpan(PlotPanel, 3);
        }
        SpectrumMode.Checked += ModeChanged;
        TrendMode.Checked += ModeChanged;
        Chart.Plot.YLabel("AD", size: 17);
        Chart.Plot.Axes.Bottom.TickLabelStyle.FontSize = Chart.Plot.Axes.Left.TickLabelStyle.FontSize = 16;
        Chart.Plot.Axes.Left.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic { TickDensity = 0.65 };
        Chart.Plot.Axes.Right.MinimumSize = 28;
        ApplyTheme(ThemeManager.Current.CurrentUITheme);
        Rows.ItemsSource = measured == null ? adaptive : adaptive.Prepend(measured).ToArray();
        Rows.SelectedIndex = 0;
        ThemeManager.Current.CurrentUIThemeChanged += ApplyTheme;
    }

    protected override void OnClosed(EventArgs e)
    {
        ThemeManager.Current.CurrentUIThemeChanged -= ApplyTheme;
        Chart.Plot.Dispose();
        base.OnClosed(e);
    }

    private void ApplyTheme(Theme theme)
    {
        bool dark = theme == Theme.Dark;
        SpectrumPlotStyle.ApplyTheme(Chart.Plot, dark);
        primary = PlotColor.FromHex(dark ? "#65B8FF" : "#096ABA");
        secondary = PlotColor.FromHex(dark ? "#FFB468" : "#C4550A");
        PrimaryKey.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(primary.R, primary.G, primary.B));
        SecondaryKey.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(secondary.R, secondary.G, secondary.B));
        var limits = Chart.Plot.Axes.GetLimits();
        if (Rows.SelectedItem == null) return;
        Draw();
        Chart.Plot.Axes.SetLimits(limits);
        Chart.Refresh();
    }

    private void ModeChanged(object sender, RoutedEventArgs e) => Draw();
    private void Overlay_Click(object sender, RoutedEventArgs e) => Draw();
    private void Fit_Click(object sender, RoutedEventArgs e)
    {
        Fit();
        Chart.Refresh();
    }

    private void Fit()
    {
        Chart.Plot.Axes.AutoScale();
        if (!Trending && Rows.SelectedItem is Row row && row.Samples.Length > 1)
            Chart.Plot.Axes.SetLimitsX(0, row.Samples.Length - 1);
    }

    private void RowChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Trending) ShowSelection();
        else Draw();
    }

    private void Draw()
    {
        if (Rows.SelectedItem is not Row row) return;
        var plot = Chart.Plot;
        plot.Clear();
        string axis = Get(Trending ? "积分时间 (ms)" : "像素序号");
        plot.XLabel(axis, size: 17);
        plot.Axes.Bottom.Label.FontName = ScottPlot.Fonts.Detect(axis);
        plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic { IntegerTicksOnly = !Trending, TickDensity = 0.65 };
        bool canCompare = measured != null && row != measured && measured.Samples.Length == row.Samples.Length;
        SecondaryLegend.Visibility = Trending || canCompare ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Trending ? Visibility.Collapsed : Visibility.Visible;
        PeakLabel.Visibility = Trending ? Visibility.Visible : Visibility.Collapsed;
        if (Trending)
        {
            PrimaryLabel.Text = Get("平均 AD");
            var times = adaptive.Select(r => (double)r.Time).ToArray();
            AddCurve(times, adaptive.Select(r => r.Mean).ToArray(), primary);
            AddCurve(times, adaptive.Select(r => (double)r.Peak).ToArray(), secondary);
        }
        else
        {
            PrimaryLabel.Text = $"{row.Source}    {row.Time} ms";
            var pixels = Enumerable.Range(0, row.Samples.Length).Select(i => (double)i).ToArray();
            if (canCompare && Overlay.IsChecked == true) AddCurve(pixels, Values(measured!), secondary);
            AddCurve(pixels, Values(row), primary);
        }
        Fit();
        cursor = plot.Add.VerticalLine(0, 1, ScottPlot.Colors.Gray, LinePattern.Dashed);
        cursor.EnableAutoscale = false;
        ShowSelection();
    }

    private static double[] Values(Row row)
    {
        var values = new double[row.Samples.Length];
        for (int i = 0; i < values.Length; i++) values[i] = row.Samples.Span[i];
        return values;
    }

    private void AddCurve(double[] x, double[] y, PlotColor color)
    {
        var curve = Chart.Plot.Add.Scatter(x, y);
        curve.MarkerSize = Trending || x.Length == 1 ? 7 : 0;
        curve.LineWidth = Trending ? 2.5f : 1.35f;
        curve.Color = color;
    }

    private static string Summary(Row row) =>
        $"{row.Time} ms     {Get("平均 AD")}  {row.Mean:0.##}     {Get("峰值 AD")}  {row.Peak:0.##}";

    private void ShowSelection()
    {
        if (cursor == null || Rows.SelectedItem is not Row row) return;
        cursor.IsVisible = Trending && row != measured;
        cursor.Position = row.Time;
        Readout.Text = Trending && row == measured ? Get("趋势仅包含自适应暗表的实测档位。") : Summary(row);
        Chart.Refresh();
    }

    private void PlotLeave(object sender, MouseEventArgs e) => ShowSelection();

    private void PlotMove(object sender, MouseEventArgs e)
    {
        if (cursor == null || Rows.SelectedItem is not Row row) return;
        var point = e.GetPosition(Chart);
        var dpi = VisualTreeHelper.GetDpi(Chart);
        var pixel = new Pixel(point.X * dpi.DpiScaleX, point.Y * dpi.DpiScaleY);
        var rect = Chart.Plot.LastRender.DataRect;
        double x = Chart.Plot.GetCoordinates(pixel).X;
        if (e.LeftButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed ||
            pixel.X < rect.Left || pixel.X > rect.Right || pixel.Y < rect.Top || pixel.Y > rect.Bottom || !double.IsFinite(x))
        {
            ShowSelection();
            return;
        }

        if (Trending)
        {
            var closest = adaptive.MinBy(r => Math.Abs(r.Time - x))!;
            cursor.Position = closest.Time;
            Readout.Text = Summary(closest);
        }
        else
        {
            if (x < -0.5 || x > row.Samples.Length - 0.5) { ShowSelection(); return; }
            int i = Math.Clamp((int)Math.Round(x), 0, row.Samples.Length - 1);
            cursor.Position = i;
            Readout.Text = $"{Get("像素序号")}  {i}     {row.Source}  {row.Samples.Span[i]:0.##} AD"
                + (Overlay.IsChecked == true && Overlay.IsVisible && measured != null ? $"     {measured.Source}  {measured.Samples.Span[i]:0.##} AD" : "");
        }
        cursor.IsVisible = true;
        Chart.Refresh();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        string prompt = serialNumber == null
            ? Get("确认清空当前连接的校零数据？未读取到设备序列号，不会修改校零文件。")
            : Format($"确认清空光谱仪 {serialNumber} 的实采暗谱和自适应暗表？主程序与独立 Spectrum 共用这份数据。");
        if (MessageBox.Show(this, prompt, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            DialogResult = true;
    }
}
