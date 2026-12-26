using ColorVision.Themes;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ProjectARVRPro.Process.Calibration;

internal sealed partial class OpticalCalibrationWindow : Window
{
    internal IReadOnlyList<OpticalCalibration> Profiles { get; private set; } = [];
    internal string? SelectedId { get; private set; }
    internal bool CalibrationEnabled => EnableCalibration.IsChecked == true;
    private OpticalCalibrationDraft? Selected => ProfileList.SelectedItem as OpticalCalibrationDraft;

    internal OpticalCalibrationWindow(IReadOnlyList<OpticalCalibration> profiles, string? selectedId, bool enabled)
    {
        InitializeComponent();
        this.ApplyCaption();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        foreach (var profile in profiles)
            ProfileList.Items.Add(new OpticalCalibrationDraft(profile));
        EnableCalibration.IsChecked = enabled;
        ProfileList.SelectedItem = ProfileList.Items.OfType<OpticalCalibrationDraft>().FirstOrDefault(p => p.Id == selectedId);
        RefreshSelection();
        DataObject.AddPastingHandler(Editor, OnPasting);
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshSelection();

    private void RefreshSelection()
    {
        var draft = Selected;
        Editor.DataContext = draft;
        Editor.Visibility = draft != null ? Visibility.Visible : Visibility.Collapsed;
        DisabledMessage.Visibility = draft == null ? Visibility.Visible : Visibility.Collapsed;
        DiscardButton.Visibility = draft?.IsNew == true ? Visibility.Visible : Visibility.Collapsed;
        Editor.ScrollToTop();
        SetStatus(DisplayText.Get("关闭标定会保留所选光机和已填参数，仅影响本组后续测试。"));
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var draft = new OpticalCalibrationDraft();
        // 放弃新增时回到此前选择的光机，避免误切换为列表中的最后一台。
        ProfileList.Items.Insert(ProfileList.SelectedIndex + 1, draft);
        ProfileList.SelectedItem = draft;
        ProfileList.ScrollIntoView(draft);
        NameBox.Focus();
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { IsNew: true } draft)
            return;
        int index = ProfileList.SelectedIndex;
        ProfileList.Items.Remove(draft);
        ProfileList.SelectedIndex = index - 1;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        Selected?.SetPoints([]);
        SetStatus(DisplayText.Get("已清空 MTF 数值，保留视场布局及其他光机参数。"));
    }

    private void RemoveField_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } draft || sender is not Button { DataContext: OpticalCalibrationDraft.PointRow row }) return;
        draft.RemoveField(row);
        SetStatus(DisplayText.Format($"已移除 {row.Label}，当前共 {draft.Rows.Count} 行。"));
    }

    private void RestoreFields_Click(object sender, RoutedEventArgs e) => AddFields(OpticalMtfField.Default048);

    private void AddField_Click(object sender, RoutedEventArgs e)
    {
        string text = FieldRadius.Text.Trim().TrimEnd('f', 'F');
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal radius) || radius is < 0 or > 1)
        {
            SetStatus(DisplayText.Get("视场值须在 0 到 1 之间，0 表示中心。"), true);
            FieldRadius.Focus();
            return;
        }
        if (radius == 0)
            AddFields([new(0, MtfPosition.Center)]);
        else if (FieldPosition.SelectedItem is ComboBoxItem { Tag: MtfPosition position })
            AddFields([new(radius, position)]);
        else
            AddFields(OpticalMtfField.Corners(radius));
    }

    private void AddFields(IEnumerable<OpticalMtfField> fields)
    {
        if (Selected is not { } draft) return;
        int count = draft.AddFields(fields);
        SetStatus(count == 0 ? DisplayText.Get("所选视场已存在，原有数值已保留。")
            : DisplayText.Format($"已添加 {count} 行，当前共 {draft.Rows.Count} 行。"));
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && Selected != null && e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control
            && Keyboard.FocusedElement is not TextBox)
        {
            e.Handled = true;
            PasteFromClipboard();
        }
    }

    private void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        // 单个数值仍由输入框处理。多单元格粘贴（含右键菜单）直接替换整表。
        if (e.SourceDataObject.GetData(DataFormats.UnicodeText) is not string text
            || text.TrimEnd('\r', '\n').IndexOfAny(['\t', '\r', '\n']) < 0)
            return;
        e.CancelCommand();
        ApplyTable(text);
    }

    private void Paste_Click(object sender, RoutedEventArgs e) => PasteFromClipboard();

    private void PasteFromClipboard()
    {
        try
        {
            ApplyTable(Clipboard.GetText());
        }
        catch (ExternalException)
        {
            SetStatus(DisplayText.Get("暂时无法读取剪贴板，请重新复制并粘贴。"), true);
        }
    }

    private void ApplyTable(string text)
    {
        if (Selected is not { } draft)
            return;
        if (!OpticalMtfClipboard.TryParse(text, PasteScale.SelectedIndex == 1, draft.Rows.Select(r => r.Field).ToArray(), out var points, out string error))
        {
            SetStatus(error, true);
            return;
        }
        draft.SetPoints(points);
        SetStatus(DisplayText.Format($"已粘贴 {points.Count} 组 H、V，保存前请核对视场、方向和比例。"));
    }

    private void SetStatus(string message, bool error = false)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerBrush" : "CV.Text.Secondary");
        Status.Text = message;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (CalibrationEnabled && Selected == null)
        {
            SetStatus(DisplayText.Get("启用前请选择或新增一套光机标定。"), true);
            return;
        }
        var profiles = new List<OpticalCalibration>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var draft in ProfileList.Items.OfType<OpticalCalibrationDraft>())
        {
            string? error = draft.Read(out var profile);
            if (error != null || !names.Add(profile.Name))
            {
                ProfileList.SelectedItem = draft;
                ProfileList.ScrollIntoView(draft);
                SetStatus(error ?? DisplayText.Get("标定名称重复，请为每套光机标定填写不同的名称。"), true);
                return;
            }
            profiles.Add(profile);
        }
        Profiles = profiles;
        SelectedId = Selected?.Id;
        DialogResult = true;
    }
}
