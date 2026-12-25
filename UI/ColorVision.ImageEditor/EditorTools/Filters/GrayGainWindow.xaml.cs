using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ColorVision.ImageEditor.EditorTools.Filters;

internal partial class GrayGainWindow : Window
{
    private readonly IDrawingVisual? _target;
    private readonly Action<GrayGainCurve, IDrawingVisual?> _apply;
    private readonly List<GainAnchor> _anchors;
    private int _selected;
    private bool _refreshing;

    internal GrayGainWindow(GrayGainCurve curve, IDrawingVisual? target, Action<GrayGainCurve, IDrawingVisual?> apply)
    {
        _target = target;
        _apply = apply;
        _anchors = [.. curve.Anchors];
        InitializeComponent();
        if (target == null) Scope.Items.RemoveAt(1);
        Scope.SelectedIndex = target == null ? 0 : 1;
        Scope.SelectionChanged += (_, _) => UpdatePreview();
        Loaded += (_, _) => Refresh();
    }

    private static readonly double LogRange = Math.Log(GrayGainCurve.Maximum / GrayGainCurve.Minimum);
    private double X(int level) => Plot.ActualWidth * level / 255;
    private double Y(double gain) => Plot.ActualHeight * Math.Log(GrayGainCurve.Maximum / gain) / LogRange;
    private int ToLevel(Point p) => (int)Math.Round(255 * Math.Clamp(p.X / Plot.ActualWidth, 0, 1));
    private double ToGain(Point p) => Math.Round(GrayGainCurve.Maximum * Math.Exp(-LogRange * Math.Clamp(p.Y / Plot.ActualHeight, 0, 1)), 2);

    private void Draw()
    {
        double w = Plot.ActualWidth, h = Plot.ActualHeight;
        if (w <= 0 || h <= 0) return;
        Plot.Children.Clear();
        void Label(double x, double y, string text)
        {
            var label = new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.LightSteelBlue };
            Canvas.SetLeft(label, x);
            Canvas.SetTop(label, y);
            Plot.Children.Add(label);
        }
        foreach (double gain in new[] { 0.1, 0.25, 0.5, 1, 2, 5, 10, 20 })
        {
            Plot.Children.Add(new Line { X2 = w, Y1 = Y(gain), Y2 = Y(gain), Stroke = Brushes.LightSteelBlue, Opacity = gain == 1 ? 0.6 : 0.15 });
            Label(-40, Y(gain) - 8, $"{gain:g}×");
        }
        foreach (int level in new[] { 0, 64, 128, 192, 255 })
        {
            Plot.Children.Add(new Line { X1 = X(level), X2 = X(level), Y2 = h, Stroke = Brushes.LightSteelBlue, Opacity = 0.18 });
            Label(X(level) - 8, h + 5, level.ToString());
        }
        var curve = new GrayGainCurve(_anchors);
        Polyline line = new() { Stroke = Brushes.Turquoise, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
        for (int i = 0; i <= 255; i++) line.Points.Add(new Point(X(i), Y(curve.GainAt(i))));
        Plot.Children.Add(line);
        for (int i = 0; i < _anchors.Count; i++)
        {
            var anchor = _anchors[i];
            var dot = new Ellipse { Width = 11, Height = 11, Fill = i == _selected ? Brushes.Orange : Brushes.White, Stroke = Brushes.Black };
            Canvas.SetLeft(dot, X(anchor.Level) - 5.5);
            Canvas.SetTop(dot, Y(anchor.Gain) - 5.5);
            Plot.Children.Add(dot);
        }
    }

    private int Hit(Point p) => _anchors.FindIndex(a => (new Point(X(a.Level), Y(a.Gain)) - p).Length <= 8);

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        Plot.Focus();
        Point p = e.GetPosition(Plot);
        _selected = Hit(p);
        if (_selected < 0)
        {
            int level = ToLevel(p);
            _selected = _anchors.FindIndex(a => a.Level >= level);
            var anchor = new GainAnchor(level, ToGain(p));
            if (_anchors[_selected].Level == level) _anchors[_selected] = anchor;
            else _anchors.Insert(_selected, anchor);
        }
        Plot.CaptureMouse();
        Refresh();
    }

    private void Drag(object sender, MouseEventArgs e)
    {
        if (!Plot.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        Point p = e.GetPosition(Plot);
        MoveAnchor(ToLevel(p), ToGain(p));
    }

    private void EndDrag(object sender, MouseButtonEventArgs e) => Plot.ReleaseMouseCapture();

    private void MoveAnchor(int level, double gain)
    {
        var previous = _anchors[_selected];
        level = _selected == 0 || _selected == _anchors.Count - 1 ? previous.Level :
            Math.Clamp(level, _anchors[_selected - 1].Level + 1, _anchors[_selected + 1].Level - 1);
        var next = new GainAnchor(level, Math.Clamp(gain, GrayGainCurve.Minimum, GrayGainCurve.Maximum));
        if (previous == next) return;
        _anchors[_selected] = next;
        Refresh();
    }

    private void RemoveAnchor(object sender, MouseButtonEventArgs e)
    {
        Delete(Hit(e.GetPosition(Plot)));
        e.Handled = true;
    }

    private void Delete(int index)
    {
        if (index <= 0 || index >= _anchors.Count - 1) return;
        _anchors.RemoveAt(index);
        _selected = index - 1;
        Refresh();
    }

    private void EditKey(object sender, KeyEventArgs e)
    {
        var a = _anchors[_selected];
        switch (e.Key)
        {
            case Key.Delete: Delete(_selected); break;
            case Key.Left: MoveAnchor(a.Level - 1, a.Gain); break;
            case Key.Right: MoveAnchor(a.Level + 1, a.Gain); break;
            case Key.Up: MoveAnchor(a.Level, a.Gain + 0.01); break;
            case Key.Down: MoveAnchor(a.Level, a.Gain - 0.01); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Refresh()
    {
        var a = _anchors[_selected];
        LevelLabel.Text = DisplayText.Format($"灰度 {a.Level}");
        GainLabel.Text = $"{a.Gain:F2}×";
        _refreshing = true;
        Gain.Value = a.Gain;
        _refreshing = false;
        Draw();
        UpdatePreview();
    }

    private void ChangeGain(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_refreshing && IsLoaded) MoveAnchor(_anchors[_selected].Level, Math.Round(e.NewValue, 2));
    }

    private void PlotSizeChanged(object sender, SizeChangedEventArgs e) => Draw();
    private void PreviewChanged(object sender, RoutedEventArgs e) => UpdatePreview();

    private void UpdatePreview(bool commit = false) =>
        _apply(commit || Preview.IsChecked == true ? new GrayGainCurve(_anchors) : GrayGainCurve.Identity,
            Scope.SelectedIndex == 1 ? _target : null);

    private void Accept(object sender, RoutedEventArgs e)
    {
        UpdatePreview(commit: true);
        DialogResult = true;
    }

    private void SetCurve(GrayGainCurve curve)
    {
        _anchors.Clear();
        _anchors.AddRange(curve.Anchors);
        _selected = 0;
        Refresh();
    }

    private void ResetCurve(object sender, RoutedEventArgs e) => SetCurve(GrayGainCurve.Identity);

    private void LoadCurve(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "JSON|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var file = File.OpenRead(dialog.FileName);
            if (file.Length > 65536) throw new InvalidDataException(DisplayText.Get("曲线文件过大。"));
            SetCurve(new GrayGainCurve(JsonSerializer.Deserialize<GainAnchor[]>(file) ?? []));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveCurve(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "JSON|*.json", FileName = "GrayGain.json" };
        if (dialog.ShowDialog(this) != true) return;
        try { File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(_anchors)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
