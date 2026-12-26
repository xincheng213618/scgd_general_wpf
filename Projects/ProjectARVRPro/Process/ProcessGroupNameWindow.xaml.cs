using ColorVision.Themes;
using System.Windows;

namespace ProjectARVRPro.Process;

public partial class ProcessGroupNameWindow : Window
{
    private readonly ProcessManager _manager;
    private readonly ProcessGroup? _group;
    private readonly string _originalName;

    internal ProcessGroupNameWindow(ProcessManager manager, ProcessGroup? group)
    {
        _manager = manager;
        _group = group;
        _originalName = group?.Name ?? string.Empty;
        InitializeComponent();
        this.ApplyCaption();
        Title = DisplayText.Get(group == null ? "添加流程组" : "重命名流程组");
        HeadingText.Text = Title;
        DescriptionText.Text = DisplayText.Get(group == null
            ? "为新的产品或检测方案创建流程组。"
            : "修改组名，保留组内流程及其配置。");
        if (group == null && manager.ProcessGroups.Any(g => g.ProcessMetas.Count > 0))
        {
            SourcePanel.Visibility = Visibility.Visible;
            SourceBox.Items.Add(DisplayText.Get("空白组（不复制）"));
            foreach (var source in manager.ProcessGroups.Where(g => g.ProcessMetas.Count > 0))
                SourceBox.Items.Add(source);
            SourceBox.SelectionChanged += (_, _) => DescriptionText.Text = SourceBox.SelectedItem is ProcessGroup
                ? DisplayText.Get("复制步骤和参数。新组可独立调整，流程模板仍与原组共用。")
                : DisplayText.Get("为新的产品或检测方案创建流程组。");
            SourceBox.SelectedIndex = Math.Max(0, SourceBox.Items.IndexOf(manager.ActiveGroup));
        }
        SaveButton.Content = DisplayText.Get(group == null ? "创建" : "保存");
        NameBox.Text = _originalName;
        NameBox.TextChanged += (_, _) => UpdateValidation(showError: true);
        UpdateValidation(showError: false);
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private void UpdateValidation(bool showError)
    {
        string? error = _manager.GetGroupNameError(NameBox.Text, _group);
        ErrorText.Text = showError ? error ?? string.Empty : string.Empty;
        SaveButton.IsEnabled = error == null
            && (_group == null || !string.Equals(NameBox.Text.Trim(), _originalName, StringComparison.Ordinal));
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string error;
        bool saved = _group == null
            ? _manager.TryAddGroup(NameBox.Text, out error, SourceBox.SelectedItem as ProcessGroup)
            : _manager.TryRenameGroup(_group, NameBox.Text, out error);
        if (!saved)
        {
            ErrorText.Text = error;
            return;
        }
        DialogResult = true;
    }
}
