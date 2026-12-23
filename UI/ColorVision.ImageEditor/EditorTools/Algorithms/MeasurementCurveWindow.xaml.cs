using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using ScottPlot;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PlotColor = ScottPlot.Color;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

internal enum CurveColor { Signal, High, Low, Red, Green, Blue, Reference }
internal sealed record CurveLine(string Label, double[] Values, CurveColor Color = CurveColor.Signal);
internal sealed record CurveGuide(double Position, CurveColor Color, string? Label = null, bool Horizontal = false);
internal sealed record CurvePoints(string Label, Coordinates[] Positions, CurveColor Color);
internal sealed record MeasurementCurve(string Value, string Detail, string XLabel, string YLabel, double[] X, CurveLine[] Lines,
    CurveGuide[] Guides, CurvePoints[]? Points = null, Func<int, string>? Readout = null, (double Left, double Right)? InitialRange = null);

/// <summary>Bind results to the measured pixels, without holding a lease while the user reads the table.</summary>
internal sealed record CurveSource(ImageProcessingContext Image, ImageSelectionScope Scope)
{
    internal void Check()
    {
        if (!TransientRoiSelectionSession.IsSourceScopeCurrent(Image, Scope))
            throw new InvalidOperationException(DisplayText.Get("原图已切换或发生变化，请重新测量后查看曲线。"));
    }
}

internal partial class MeasurementCurveWindow : Window
{
    private readonly CurveSource _source;
    private readonly string _key;
    private readonly Func<int, CancellationToken, Task<MeasurementCurve>> _read;
    private CancellationTokenSource? _loading;
    private MeasurementCurve? _curve;

    internal static void Attach<T>(DataGrid grid, string hint, Action<T> open) where T : class
    {
        grid.ToolTip = hint;
        grid.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject element
                || ItemsControl.ContainerFromElement(grid, element) is not DataGridRow { Item: T item }) return;
            e.Handled = true;
            open(item);
        };
        grid.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || grid.SelectedItem is not T item) return;
            e.Handled = true;
            open(item);
        };
    }

    internal static void Open(Window owner, CurveSource source, string key, string title, string[] choices, int selected,
        Func<int, CancellationToken, Task<MeasurementCurve>> read)
    {
        foreach (Window child in owner.OwnedWindows)
        {
            if (child is not MeasurementCurveWindow window || window._key != key) continue;
            window.Selector.SelectedIndex = selected;
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            return;
        }
        new MeasurementCurveWindow(source, key, title, choices, selected, read) { Owner = owner }.Show();
    }

    private MeasurementCurveWindow(CurveSource source, string key, string title, string[] choices, int selected,
        Func<int, CancellationToken, Task<MeasurementCurve>> read)
    {
        InitializeComponent();
        this.ApplyCaption();
        _source = source;
        _key = key;
        _read = read;
        Title = Heading.Text = title;
        Selector.ItemsSource = choices;
        Selector.Visibility = choices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        Selector.SelectedIndex = selected;
        ContentRendered += Start;
        Closed += (_, _) =>
        {
            _loading?.Cancel();
            _source.Image.DocumentScopeChanged -= SourceChanged;
            ThemeManager.Current.CurrentUIThemeChanged -= DrawCurve;
        };
    }

    private void Start(object? sender, EventArgs e)
    {
        ContentRendered -= Start;
        _source.Image.DocumentScopeChanged += SourceChanged;
        ThemeManager.Current.CurrentUIThemeChanged += DrawCurve;
        Selector.SelectionChanged += (_, _) => LoadSelection();
        LoadSelection();
    }

    private void SourceChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => SourceChanged(sender, e)); return; }
        if (IsLoaded && !TransientRoiSelectionSession.IsSourceScopeCurrent(_source.Image, _source.Scope)) Close();
    }

    private async void LoadSelection()
    {
        if (Selector.Items.Count > 0 && Selector.SelectedIndex < 0) return;
        _loading?.Cancel();
        using var pending = new CancellationTokenSource();
        _loading = pending;
        _curve = null;
        Chart.Visibility = Visibility.Hidden;
        Detail.Text = CursorText.Text = ValueLabel.Text = "";
        Legend.Children.Clear();
        Status.Text = DisplayText.Get("正在读取曲线…");
        try
        {
            _source.Check();
            var curve = await _read(Selector.SelectedIndex, pending.Token);
            pending.Token.ThrowIfCancellationRequested();
            _source.Check();
            _curve = curve;
            ValueLabel.Text = curve.Value;
            Detail.Text = curve.Detail;
            Status.Text = "";
            Chart.Visibility = Visibility.Visible;
            DrawCurve(ThemeManager.Current.CurrentUITheme);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (pending.IsCancellationRequested) return;
            _curve = null;
            Chart.Visibility = Visibility.Hidden;
            Status.Text = error.Message;
        }
        finally { if (ReferenceEquals(_loading, pending)) _loading = null; }
    }

    private void DrawCurve(Theme theme)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => DrawCurve(theme)); return; }
        if (_curve is not { } curve || !IsLoaded) return;
        bool dark = theme == Theme.Dark;
        var plot = Chart.Plot;
        plot.Clear();
        Legend.Children.Clear();
        SpectrumPlotStyle.ApplyTheme(plot, dark);
        plot.XLabel(curve.XLabel, size: 16);
        plot.YLabel(curve.YLabel, size: 16);
        plot.Axes.Bottom.Label.FontName = plot.Axes.Left.Label.FontName = ScottPlot.Fonts.Detect("平均灰度");
        plot.Axes.Bottom.TickLabelStyle.FontSize = plot.Axes.Left.TickLabelStyle.FontSize = 15;
        // The last pixel tick is centred on its position and can straddle the right frame.
        plot.Axes.Right.MinimumSize = 32;
        if (plot.Axes.Left is ScottPlot.AxisPanels.AxisBase left) left.PaddingBetweenTickAndAxisLabels = new(9);
        if (plot.Axes.Bottom is ScottPlot.AxisPanels.AxisBase bottom) bottom.PaddingBetweenTickAndAxisLabels = new(7);
        foreach (var line in curve.Lines)
        {
            var series = plot.Add.Scatter(curve.X, line.Values);
            series.Color = Label(line.Label, line.Color);
            series.LineWidth = 2;
            series.MarkerSize = curve.X.Length == 1 ? 7 : 0;
            series.LinePattern = line.Color switch { CurveColor.Red => LinePattern.Dashed, CurveColor.Blue => LinePattern.Dotted, _ => LinePattern.Solid };
        }
        foreach (var guide in curve.Guides)
        {
            var color = Label(guide.Label, guide.Color);
            if (guide.Horizontal) plot.Add.HorizontalLine(guide.Position, 1.5f, color, LinePattern.Dashed);
            else plot.Add.VerticalLine(guide.Position, 1.5f, color, LinePattern.Dashed);
        }
        foreach (var group in curve.Points ?? [])
        {
            var markers = plot.Add.Scatter(group.Positions);
            markers.LineWidth = 0;
            markers.MarkerSize = 8;
            markers.Color = Label(group.Label, group.Color);
        }
        plot.Axes.AutoScale();
        if (curve.InitialRange is { } range) plot.Axes.SetLimitsX(range.Left, range.Right);
        Chart.Refresh();

        PlotColor Label(string? text, CurveColor role)
        {
            var color = PlotColor.FromHex(role switch
            {
                CurveColor.Red => dark ? "#FF8585" : "#BD3535",
                CurveColor.Green or CurveColor.High => dark ? "#62D9A8" : "#087957",
                CurveColor.Blue => dark ? "#89B8FF" : "#3267CD",
                CurveColor.Low => dark ? "#FFB55E" : "#B85407",
                CurveColor.Reference => dark ? "#D3BAFF" : "#7844A4",
                _ => dark ? "#73BEFF" : "#176FB3",
            });
            if (!string.IsNullOrEmpty(text))
                Legend.Children.Add(new TextBlock
                {
                    Text = "●  " + text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 3, 16, 3),
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(color.Red, color.Green, color.Blue))
                });
            return color;
        }
    }

    private void ResetView(object sender, RoutedEventArgs e)
    {
        if (_curve == null) return;
        Chart.Plot.Axes.AutoScale();
        Chart.Refresh();
    }

    private void ClearSample(object sender, MouseEventArgs e) => CursorText.Text = "";

    private void ReadSample(object sender, MouseEventArgs e)
    {
        if (_curve is not { } curve) return;
        var point = e.GetPosition(Chart);
        var dpi = VisualTreeHelper.GetDpi(Chart);
        double x = Chart.Plot.GetCoordinates(new Pixel(point.X * dpi.DpiScaleX, point.Y * dpi.DpiScaleY)).X;
        if (!double.IsFinite(x) || x < curve.X[0] || x > curve.X[^1]) { CursorText.Text = ""; return; }
        int index = Array.BinarySearch(curve.X, x);
        if (index < 0)
        {
            index = ~index;
            if (x - curve.X[index - 1] <= curve.X[index] - x) index--;
        }
        CursorText.Text = $"{curve.XLabel}  {curve.X[index]:G7}     " +
            string.Join("     ", curve.Lines.Select(line => $"{line.Label}  {line.Values[index]:G7}")) + curve.Readout?.Invoke(index);
    }
}
