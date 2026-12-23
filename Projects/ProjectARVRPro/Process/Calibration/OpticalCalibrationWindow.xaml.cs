using ColorVision.Themes;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ProjectARVRPro.Process.Calibration;

internal sealed partial class OpticalCalibrationWindow : Window
{
    internal IReadOnlyList<OpticalCalibration> Profiles { get; private set; } = [];
    internal string? SelectedId { get; private set; }
    private OpticalCalibrationDraft? Selected => ProfileList.SelectedItem as OpticalCalibrationDraft;

    internal OpticalCalibrationWindow(IReadOnlyList<OpticalCalibration> profiles, string? selectedId)
    {
        InitializeComponent();
        this.ApplyCaption();
        foreach (var profile in profiles)
            ProfileList.Items.Add(new OpticalCalibrationDraft(profile));
        ProfileList.SelectedIndex = 0;
        if (ProfileList.Items.OfType<OpticalCalibrationDraft>().FirstOrDefault(p => p.Id == selectedId) is { } draft)
            ProfileList.SelectedItem = draft;
        DataObject.AddPastingHandler(Editor, OnPasting);
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var draft = Selected;
        Editor.DataContext = draft;
        Editor.Visibility = draft != null ? Visibility.Visible : Visibility.Collapsed;
        DisabledMessage.Visibility = draft == null ? Visibility.Visible : Visibility.Collapsed;
        DiscardButton.Visibility = draft?.IsNew == true ? Visibility.Visible : Visibility.Collapsed;
        Editor.ScrollToTop();
        SetStatus(DisplayText.Get("保存全部修改，并将左侧选项应用到当前流程组。"));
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
        SetStatus(DisplayText.Get("已清空九点基准，光通量和均匀性保持不变。"));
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
        if (!OpticalMtfClipboard.TryParse(text, PasteScale.SelectedIndex == 1, out var points, out string error))
        {
            SetStatus(error, true);
            return;
        }
        draft.SetPoints(points);
        SetStatus(DisplayText.Get("已粘贴 9 组 H、V，保存前请核对点号、方向和比例。"));
    }

    private void SetStatus(string message, bool error = false)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerBrush" : "CV.Text.Secondary");
        Status.Text = message;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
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
