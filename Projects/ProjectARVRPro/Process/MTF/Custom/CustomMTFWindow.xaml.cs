using ColorVision.Themes;
using Newtonsoft.Json;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProjectARVRPro.Process.MTF;

public partial class CustomMTFWindow : Window
{
    private readonly CustomMTFConfig[] peers;
    private bool refreshPending;
    internal CustomMTFConfig Draft { get; }

    internal static bool TryEdit(Window? owner, CustomMTFProcess process, IEnumerable<CustomMTFConfig> otherScreens)
    {
        var editor = new CustomMTFWindow(process.Config, otherScreens) { Owner = owner };
        if (editor.ShowDialog() != true) return false;
        process.Config = editor.Draft;
        return true;
    }

    internal CustomMTFWindow(CustomMTFConfig source, IEnumerable<CustomMTFConfig> otherScreens)
    {
        Draft = JsonConvert.DeserializeObject<CustomMTFConfig>(JsonConvert.SerializeObject(source))!;
        peers = otherScreens.ToArray();
        InitializeComponent();
        this.ApplyCaption();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        DataContext = Draft;
        FieldRows.ItemsSource = Draft.Fields;
        AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource != Code) QueueRefresh();
        }));
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => QueueRefresh()));
        AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => QueueRefresh()));
        DirectionBox.SelectionChanged += (_, _) =>
        {
            if (Tabs.SelectedIndex == 1)
                Dispatcher.InvokeAsync(() => Mappings.ItemsSource = Draft.Points().ToList(), DispatcherPriority.DataBind);
            QueueRefresh();
        };
        Tabs.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != Tabs) return;
            if (Tabs.SelectedIndex == 1) Mappings.ItemsSource = Draft.Points().ToList();
            QueueRefresh();
        };
        RefreshPreview();
    }

    private void QueueRefresh()
    {
        if (refreshPending) return;
        refreshPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            refreshPending = false;
            RefreshPreview();
        }, DispatcherPriority.DataBind);
    }

    private void ApplyPreset(object sender, RoutedEventArgs e)
    {
        string preset = (string)((ComboBoxItem)Presets.SelectedItem).Tag;
        // 套用布局只替换点位和限值。保留现有画面和节点标识，避免破坏对接。
        Draft.Fields = CustomMTFConfig.CreateFields(preset);
        FieldRows.ItemsSource = Draft.Fields;
        Tabs.SelectedIndex = 0;
        QueueRefresh();
    }

    private void AddField(object sender, RoutedEventArgs e)
    {
        decimal radius = Draft.Fields.Any(f => f.Center) ? .5m : 0;
        Draft.Fields.Add(new CustomMTFField { Radius = radius, Center = radius == 0 });
        FieldRows.Items.Refresh();
        QueueRefresh();
    }

    private void RemoveField(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CustomMTFField row }) return;
        Draft.Fields.Remove(row);
        FieldRows.Items.Refresh();
        QueueRefresh();
    }

    private static bool HasInputError(DependencyObject element)
    {
        if (Validation.GetHasError(element)) return true;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (HasInputError(VisualTreeHelper.GetChild(element, i))) return true;
        return false;
    }

    private void RefreshPreview()
    {
        DrawChart();
        var points = Draft.Points().ToList();
        CountLabel.Text = $"{Draft.Fields.Count} 个视场  ·  {points.Count} 个点位  ·  {points.Count * Draft.Direction.Length} 个指标";
        SourceHint.Text = (Draft.Direction == "HV"
            ? "HV 读取 resultChild 中的 horizontalAverage 和 verticalAverage。"
            : $"{Draft.Direction} 读取 result 中的 mtfValue。") + "  修正值 = 实测比例 × K + B。修改源点名只影响取值，导出字段名保持不变。";
        SaveButton.IsEnabled = CopyButton.IsEnabled = false;
        try
        {
            if (HasInputError(this)) throw new InvalidOperationException("请修正标红的数字输入。");
            var local = ProcessResultCodeExporter.GenerateCustomMtf([Draft]);
            SaveButton.IsEnabled = true;
            Code.Text = peers.Length == 0 ? local : ProcessResultCodeExporter.GenerateCustomMtf([Draft, .. peers]);
            CopyButton.IsEnabled = true;
            var point = points.FirstOrDefault(p => p.Position == "Left" && p.Field.Radius > .4m) ?? points[0];
            Example.Text = $"{Draft.ResultClassName}    →    {string.Join("    ·    ", Draft.Direction.Select(point.Key))}";
            Status.SetResourceReference(ForegroundProperty, "CV.Text.Secondary");
            Status.Text = $"标准回包 · CustomMTFTestResults  /  {Draft.OutputKey}  ·  本次导出共 {peers.Length + 1} 个画面";
        }
        catch (InvalidOperationException error)
        {
            Code.Clear();
            Example.Text = string.Empty;
            Status.Foreground = Brushes.IndianRed;
            Status.Text = error.Message;
        }
    }

    private void ShowCode(object sender, RoutedEventArgs e) => Tabs.SelectedIndex = 2;

    private void CopyCode(object sender, RoutedEventArgs e)
    {
        RefreshPreview();
        if (!CopyButton.IsEnabled) return;
        try
        {
            Clipboard.SetText(Code.Text);
            Status.Text = "已复制完整 C# 解析代码。";
        }
        catch (ExternalException)
        {
            Status.Text = "剪贴板正忙，请重试。";
        }
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        RefreshPreview();
        if (SaveButton.IsEnabled) DialogResult = true;
    }

    private void ChartSizeChanged(object sender, SizeChangedEventArgs e) => DrawChart();

    private void DrawChart()
    {
        Chart.Children.Clear();
        double w = Chart.ActualWidth, h = Chart.ActualHeight;
        if (w < 60 || h < 60) return;

        var pattern = new DrawingGroup();
        using (var dc = pattern.Open())
        {
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(88, 226, 145)), 1.35);
            for (int cell = 0; cell < 4; cell++)
            {
                double left = cell % 2 * 12, top = cell / 2 * 12;
                bool vertical = Draft.Direction == "V" || (Draft.Direction == "HV" && cell is 0 or 3);
                for (int p = 1; p < 12; p += 3)
                {
                    var start = vertical ? new Point(left + p, top) : new Point(left, top + p);
                    var end = vertical ? new Point(left + p, top + 10) : new Point(left + 10, top + p);
                    dc.DrawLine(pen, start, end);
                }
            }
        }
        var image = new DrawingImage(pattern);
        image.Freeze();
        foreach (var point in Draft.Points())
        {
            double radius = Math.Clamp((double)point.Field.Radius, 0, 1);
            double x = w / 2 + point.X * radius * (w / 2 - 23);
            double y = (h - 17) / 2 + point.Y * radius * (h / 2 - 21);
            var marker = new StackPanel { Width = 48, ToolTip = point.Source };
            marker.Children.Add(new Image { Source = image, Height = 22 });
            marker.Children.Add(new TextBlock
            {
                Text = point.Field.Label, FontSize = 11, FontFamily = new FontFamily("Segoe UI"),
                TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 2, 0, 0), Foreground = Brushes.White
            });
            Canvas.SetLeft(marker, x - 24);
            Canvas.SetTop(marker, y - 11);
            Chart.Children.Add(marker);
        }
    }
}
