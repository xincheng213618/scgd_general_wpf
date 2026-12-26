using ColorVision.Algorithms;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Evidence;
using ColorVision.Themes;
using Microsoft.Win32;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ProjectARVRPro.AlgorithmEvidence;

public partial class AlgorithmEvidenceWindow
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly List<JsonElement> _reports = [];
    private readonly Dictionary<ImageEvidenceObservation, IDisposable> _overlays = [];
    private readonly HashSet<string> _hiddenOverlays = [];
    private string? _comparisonDetailId;
    private double _overlayZoom = double.NaN;
    private GridLength _resultsHeight = new(0.48, GridUnitType.Star);

    private void SetStatusColors(Theme theme)
    {
        bool dark = theme == Theme.Dark;
        Resources["Evidence.Accepted"] = new SolidColorBrush(dark ? Color.FromRgb(112, 222, 175) : Color.FromRgb(0, 109, 73));
        Resources["Evidence.Error"] = new SolidColorBrush(dark ? Color.FromRgb(255, 146, 141) : Color.FromRgb(180, 36, 44));
    }

    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep a source row, navigation and scrollable source details reachable when filters wrap.
        FiltersViewport.MaxHeight = Math.Max(64, e.NewSize.Height - 165);
        if (ResultsTabs.Visibility == Visibility.Visible) ResultsRow.MinHeight = MinimumResultsHeight;
    }

    private double MinimumResultsHeight => Math.Clamp(Workspace.ActualHeight - 165, 108, 177);

    private void Preview_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_closed || !HasImage || e.PreviousSize.Width <= 0 || e.PreviousSize.Height <= 0) return;
        var box = EvidenceImage.EditorContext.DrawEditorContext.Zoombox;
        if (box.Child == null) return;
        // Refit a full-frame view as the comparison pane opens. Preserve the inspection point when zoomed in.
        Rect bounds = Rect.Transform(new Rect(box.Child.DesiredSize), box.ContentMatrix);
        if (bounds.Width <= e.PreviousSize.Width + 1 && bounds.Height <= e.PreviousSize.Height + 1)
            EvidenceImage.UpdateZoomAndScale();
        else box.Pan(new Vector((e.NewSize.Width - e.PreviousSize.Width) / 2, (e.NewSize.Height - e.PreviousSize.Height) / 2));
    }

    private void PresentResults(EvidenceSource source)
    {
        if (!HasImage || source != _current) return;
        ClearResults();
        var observations = source.Results;
        var boundaries = observations.Select(LuminousCorners).OfType<IReadOnlyList<AlgorithmPoint>>().ToArray();
        var reference = boundaries.Length >= 2 ? boundaries[0] : null;
        UniformGrid? columns = null;
        int selectedTab = 0;
        if (observations.Count > 1)
        {
            columns = new UniformGrid { Rows = 1, Columns = observations.Count, Margin = new Thickness(0, 6, 0, 0) };
            ResultsTabs.Items.Add(new TabItem { Header = DisplayText.Get("同图对比"), Content = columns });
        }

        foreach (var observation in observations)
        {
            string name = ShortName(observation.AlgorithmId, observation.AlgorithmName);
            var result = observation.Result;
            bool accepted = result.Status == AlgorithmResultStatus.Succeeded;
            bool canDraw = accepted && result.Artifacts.OfType<AlgorithmOverlayArtifact>().Any(a => a.Items.Count != 0);
            var overlay = new CheckBox
            {
                Content = DisplayText.Get("显示此算法叠图"), IsChecked = canDraw && !_hiddenOverlays.Contains(observation.AlgorithmId), Margin = new Thickness(8),
                Visibility = canDraw ? Visibility.Visible : Visibility.Collapsed
            };
            if (canDraw)
            {
                if (overlay.IsChecked == true) DrawObservation(observation);
                overlay.Checked += (_, _) =>
                {
                    _hiddenOverlays.Remove(observation.AlgorithmId);
                    DrawObservation(observation);
                };
                overlay.Unchecked += (_, _) =>
                {
                    _hiddenOverlays.Add(observation.AlgorithmId);
                    if (_overlays.Remove(observation, out var rendering)) rendering.Dispose();
                };
            }

            string status = DisplayText.Get(accepted ? "算法接受（待核对）" : "算法拒绝 / 调用失败");
            if (columns != null)
            {
                var header = new DockPanel { Margin = new Thickness(10, 4, 6, 0) };
                var summary = new DockPanel { Margin = new Thickness(10, 4, 6, 0) };
                if (canDraw)
                {
                    CheckBox show = new() { Content = DisplayText.Get("叠图"), ToolTip = name, Margin = new Thickness(4, 0, 0, 0) };
                    show.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(overlay.IsChecked)) { Source = overlay, Mode = BindingMode.TwoWay });
                    DockPanel.SetDock(show, Dock.Right);
                    summary.Children.Add(show);
                }
                var dot = new Ellipse { Width = 9, Height = 9, Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(AlgorithmColor(observation.AlgorithmId))), Margin = new Thickness(0, 0, 6, 0) };
                header.Children.Add(dot);
                header.Children.Add(new TextBlock { Text = name, ToolTip = observation.AlgorithmName, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                string verdict = DisplayText.Get(accepted ? "接受" : "拒绝或失败");
                var outcome = new TextBlock { Text = $"{verdict}   ·   {observation.ElapsedMs:F1} ms", ToolTip = status, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                outcome.SetResourceReference(ForegroundProperty, accepted ? "Evidence.Accepted" : "Evidence.Error");
                summary.Children.Add(outcome);
                DockPanel.SetDock(header, Dock.Top);
                DockPanel.SetDock(summary, Dock.Top);
                TextBox text = CreateText(Overview(observation, reference));
                text.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                var column = new DockPanel { Children = { header, summary, text } };
                var cell = new Border { Child = column, BorderThickness = new Thickness(columns.Children.Count == 0 ? 0 : 1, 0, 0, 0) };
                cell.SetResourceReference(BorderBrushProperty, "CV.Border.Control");
                columns.Children.Add(cell);
            }

            var content = new StackPanel();
            var heading = new DockPanel();
            DockPanel.SetDock(overlay, Dock.Right);
            heading.Children.Add(overlay);
            heading.Children.Add(new TextBlock
            {
                Text = DisplayText.Format($"{status}  ·  算法调用 {observation.ElapsedMs:F1} ms"),
                FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 7, 6, 7),
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(heading);
            if (result.GetArtifact<AlgorithmTableArtifact>("RGB-cross-separation") is { Rows.Count: > 0 } cross)
                content.Children.Add(CrossMeasurements(cross));
            content.Children.Add(CreateText(Details(result)));
            Expander diagnostics = new() { Header = DisplayText.Get("完整诊断（JSON）"), Margin = new Thickness(8) };
            diagnostics.Expanded += (_, _) => diagnostics.Content ??= CreateText(JsonSerializer.Serialize(result, JsonOptions));
            content.Children.Add(diagnostics);
            if (_comparisonDetailId == observation.AlgorithmId) selectedTab = ResultsTabs.Items.Count;
            ResultsTabs.Items.Add(new TabItem { Header = name, Tag = observation.AlgorithmId, ToolTip = observation.AlgorithmName,
                Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        }
        ResultsTabs.SelectedIndex = selectedTab;
        ResultsRow.MinHeight = MinimumResultsHeight;
        ResultsRow.Height = _resultsHeight;
        ResultsTabs.Visibility = ResultsSplitter.Visibility = Visibility.Visible;
        int acceptedCount = observations.Count(item => item.Result.Status == AlgorithmResultStatus.Succeeded);
        StatusText.Text = acceptedCount == 0
            ? DisplayText.Format($"已验证 {observations.Count} 个算法，均未接受此图。请查看下方的失败原因。")
            : DisplayText.Format($"已验证 {observations.Count} 个算法，接受 {acceptedCount} 个。已跳过缺图 {SkippedCount} 条。请核对叠图。");
    }

    // Only these adapters share the validated LT, RT, RB, LB pixel convention.
    private static IReadOnlyList<AlgorithmPoint>? LuminousCorners(ImageEvidenceObservation observation)
    {
        if (observation.Result.Status != AlgorithmResultStatus.Succeeded ||
            observation.AlgorithmId is not ("luminous.robust-v2" or "luminous.legacy" or ServerAaLuminousEvidenceAlgorithm.Id)) return null;
        var boundary = observation.Result.GetArtifact<AlgorithmGeometryArtifact>("boundary");
        return boundary?.CoordinateSpace == AlgorithmCoordinateSpace.Pixel && boundary.Geometries.FirstOrDefault()?.Points is { Count: 4 } points
            ? points : null;
    }

    private static string Overview(ImageEvidenceObservation observation, IReadOnlyList<AlgorithmPoint>? reference)
    {
        var result = observation.Result;
        StringBuilder text = new();
        foreach (var failure in result.Failures) text.AppendLine(failure.Message);
        if (LuminousCorners(observation) is { } corners)
        {
            string[] labels = [DisplayText.Get("左上"), DisplayText.Get("右上"), DisplayText.Get("右下"), DisplayText.Get("左下")];
            for (int i = 0; i < corners.Count; i++)
                text.AppendLine($"{labels[i]}   ({corners[i].X:F2}, {corners[i].Y:F2}) px");
            if (reference == corners) text.AppendLine(DisplayText.Get("角点对比基准"));
            else if (reference != null)
            {
                double max = corners.Zip(reference, (a, b) => double.Hypot(a.X - b.X, a.Y - b.Y)).Max();
                text.AppendLine(DisplayText.Format($"最大角点偏移 {max:F2} px"));
            }
        }
        foreach (var measurement in result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements))
            text.AppendLine($"{measurement.Name}  {measurement.Value:F4} {measurement.Unit}");
        foreach (var diagnostic in result.Diagnostics.Messages) text.AppendLine(diagnostic.Message);
        return text.ToString().TrimEnd();
    }

    private static FrameworkElement CrossMeasurements(AlgorithmTableArtifact cross)
    {
        // The common 3 × 3 pattern can be checked against the overlay without scrolling past raw diagnostics.
        int columns = cross.Rows.Max(row => row["column"].GetInt32());
        UniformGrid? grid = columns is > 0 and <= 3 && cross.Rows.Count <= 9 ? new() { Columns = columns } : null;
        StringBuilder text = new();
        foreach (var row in cross.Rows)
        {
            string Pixel(string key) => row[key].ValueKind == JsonValueKind.Number ? row[key].GetDouble().ToString("F3") : "—";
            bool valid = row["valid"].GetBoolean();
            text.AppendLine($"{row["point"].GetString()}  R-G {Pixel("rToGMaximumEdge_px")} px  B-G {Pixel("bToGMaximumEdge_px")} px  {(valid ? DisplayText.Get("可测") : DisplayText.Get("无效"))}");
            string warning = row["warning"].GetString() ?? "";
            if (warning.Contains("partial_arm_coverage", StringComparison.Ordinal)) text.AppendLine(DisplayText.Get("  部分十字臂覆盖不足，请核对采样位置。"));
            if (warning.Contains("saturated_samples", StringComparison.Ordinal)) text.AppendLine(DisplayText.Get("  存在饱和像素，阈值边缘可能偏移。"));
            if (grid != null)
            {
                var cell = CreateText(text.ToString().TrimEnd());
                if (!valid) cell.SetResourceReference(ForegroundProperty, "Evidence.Error");
                grid.Children.Add(cell);
                text.Clear();
            }
        }
        return grid != null ? grid : CreateText(text.ToString());
    }

    private static string Details(AlgorithmResult result)
    {
        StringBuilder summary = new();
        foreach (AlgorithmFailure failure in result.Failures) summary.AppendLine(failure.Message);
        foreach (AlgorithmMeasurement measurement in result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(artifact => artifact.Measurements))
            summary.AppendLine($"{measurement.Name}：{measurement.Value:F4} {measurement.Unit}");
        foreach (AlgorithmGeometry geometry in result.Artifacts.OfType<AlgorithmGeometryArtifact>().SelectMany(artifact => artifact.Geometries))
            summary.AppendLine($"{geometry.Id}：" + string.Join("  ", geometry.Points.Select(point => $"({point.X:F2}, {point.Y:F2})")));
        foreach (AlgorithmDiagnosticMessage diagnostic in result.Diagnostics.Messages) summary.AppendLine(diagnostic.Message);
        return summary.ToString().TrimEnd();
    }

    private static TextBox CreateText(string text) => new()
    {
        Text = text, IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap, Background = Brushes.Transparent,
        BorderThickness = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 4, 8, 6), Padding = new Thickness(2)
    };

    private void DrawObservation(ImageEvidenceObservation observation)
    {
        if (!HasImage) return;
        if (_overlays.Remove(observation, out IDisposable? previous)) previous.Dispose();
        _overlays[observation] = AlgorithmOverlayRenderer.Apply(
            EvidenceImage.EditorContext.ProcessingContext, EvidenceImage.EditorContext.DrawEditorContext, observation.Result);
    }
    private void OverlayZoomChanged(object? sender, EventArgs e)
    {
        double zoom = EvidenceImage.EditorContext.DrawEditorContext.ZoomRatio;
        if (_closed || zoom == _overlayZoom) return;
        _overlayZoom = zoom;
        foreach (ImageEvidenceObservation observation in _overlays.Keys.ToArray()) DrawObservation(observation);
    }

    private void ClearResults()
    {
        foreach (IDisposable overlay in _overlays.Values) overlay.Dispose();
        _overlays.Clear();
        if (ResultsTabs.Items.Count > 0)
            _comparisonDetailId = ResultsTabs.Items.Count > 1 ? (ResultsTabs.SelectedItem as TabItem)?.Tag as string : null;
        ResultsTabs.Items.Clear();
        if (ResultsTabs.Visibility == Visibility.Visible) _resultsHeight = ResultsRow.Height;
        ResultsTabs.Visibility = ResultsSplitter.Visibility = Visibility.Collapsed;
        ResultsRow.MinHeight = 0;
        ResultsRow.Height = new GridLength(0);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        SaveFileDialog dialog = new() { Filter = DisplayText.Get("JSON 报告 (*.json)|*.json"), FileName = $"AlgorithmEvidence_{DateTime.Now:yyyyMMdd_HHmmss}.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, SerializeReport(), Encoding.UTF8);
            StatusText.Text = DisplayText.Get("验证报告已导出。");
        }
        catch (Exception ex) { StatusText.Text = DisplayText.Format($"报告导出失败：{ex.Message}"); }
    }
    internal string SerializeReport() => JsonSerializer.Serialize(new
    {
        Schema = "ColorVision.AlgorithmEvidence.v1", ExportedAt = DateTimeOffset.Now,
        ProjectVersion = typeof(AlgorithmEvidenceWindow).Assembly.GetName().Version?.ToString(),
        ImageEditorVersion = typeof(ImageView).Assembly.GetName().Version?.ToString(),
        Samples = _reports,
        Skipped = _skipped.Select(record => new { RecordId = record.Id, record.SN, record.Model, Reason = "SourceImageMissing" }),
        SkippedFiles = _skippedFiles.Select(path => new { ImagePath = path, Reason = "SourceImageMissing" })
    }, JsonOptions);
}
