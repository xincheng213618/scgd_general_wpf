using ColorVision.Database;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using ColorVision.UI;
using ICSharpCode.AvalonEdit.Highlighting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.Engine.FlowProcessing.Nodes;

public partial class LocalAutoExposureConfigurationWindow : Window
{
    private const string LocalTemplateKind = LocalAutoExposureTemplate.Kind;
    private const int TemplateVersion = LocalAutoExposureTemplate.SchemaVersion;
    private readonly LocalTemplateStore templates = LocalAutoExposureTemplate.Store;
    private static readonly string[] BasicProperties =
        [nameof(LocalAutoExposureConfigurationDraft.StartTime), nameof(LocalAutoExposureConfigurationDraft.Saturation),
         nameof(LocalAutoExposureConfigurationDraft.MinTime), nameof(LocalAutoExposureConfigurationDraft.MaxTime)];
    private static readonly string[] AdvancedProperties =
        [nameof(LocalAutoExposureConfigurationDraft.MaxAd), nameof(LocalAutoExposureConfigurationDraft.SyncFrequency),
         nameof(LocalAutoExposureConfigurationDraft.MaxPercentage), nameof(LocalAutoExposureConfigurationDraft.SaturationDeviation),
         nameof(LocalAutoExposureConfigurationDraft.BurstThreshold)];

    private readonly string deviceJson;
    private readonly bool editingCamera;
    private LocalAutoExposureConfigurationDraft? draft;
    private bool followsDevice;
    private bool jsonMode;

    internal string ResultJson { get; private set; } = string.Empty;

    internal LocalAutoExposureConfigurationWindow(string json, PhyExpTimeCfg? deviceSettings,
        string? inheritedJson = null, bool editingCamera = false)
    {
        InitializeComponent();
        this.editingCamera = editingCamera;
        this.ApplyCaption();
        JsonText.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("JavaScript");
        deviceJson = string.IsNullOrWhiteSpace(inheritedJson)
            ? new JObject { ["expTimeCfg"] = JObject.FromObject(deviceSettings ?? new PhyExpTimeCfg()) }.ToString(Formatting.Indented)
            : inheritedJson;
        if (deviceSettings == null)
            HelpText.Text = EngineLocalization.Get("当前相机不可用。跟随设备时，表单预览软件默认值。");
        if (editingCamera)
        {
            HelpText.Text = EngineLocalization.Get("应用后，参数用于当前相机的自动曝光。");
            UseDeviceButton.Content = EngineLocalization.Get("恢复基础参数");
            UseDeviceButton.ToolTip = null;
        }
        Loaded += (_, _) => TryTemplateOperation(() =>
        {
            RefreshTemplates();
            if (editingCamera && followsDevice && LocalTemplates.Items.Count > 0)
            {
                LocalTemplates.SelectedIndex = 0;
                LoadTemplate((LocalTemplateDocument)LocalTemplates.SelectedItem);
            }
        });
        followsDevice = string.IsNullOrWhiteSpace(json);
        JsonText.Text = followsDevice ? deviceJson : json;
        if (!TryOpenForm()) SetMode(true);
    }

    internal static string? Edit(Window? owner, DisplayCameraConfig? display, string? flowJson)
    {
        bool editingCamera = flowJson == null;
        var window = new LocalAutoExposureConfigurationWindow(flowJson ?? display?.LocalAutoExposureJson ?? string.Empty,
            display?.LocalAutoExposureConfig, editingCamera ? null : display?.LocalAutoExposureJson, editingCamera)
        {
            Owner = owner,
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        return window.ShowDialog() == true ? window.ResultJson : null;
    }

    internal static void EditForCamera(DisplayCameraConfig display, Window? owner)
    {
        if (Edit(owner, display, flowJson: null) is not string result) return;
        display.LocalAutoExposureJson = result;
        ConfigHandler.GetInstance().Save<DisplayConfigManager>();
    }

    private void RefreshTemplates(string name = "")
    {
        var documents = LocalAutoExposureTemplate.List();
        LocalTemplates.ItemsSource = documents;
        LocalTemplates.SelectedItem = documents.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        LocalTemplates.Text = name;
    }

    private void LoadTemplate_Click(object sender, RoutedEventArgs e) => TryTemplateOperation(() =>
    {
        string name = LocalTemplates.Text.Trim();
        var selected = templates.ReadByName(LocalTemplateKind, name);
        LoadTemplate(selected);
        RefreshTemplates(selected.Name);
    });

    private void LoadTemplate(LocalTemplateDocument selected)
    {
        if (selected.SchemaVersion != TemplateVersion) throw new InvalidOperationException("当前版本无法读取该曝光模板。");
        followsDevice = false;
        JsonText.Text = selected.Payload;
        if (!TryOpenForm(EngineLocalization.Get("已载入本地模板。"))) SetMode(true);
    }

    private void SaveTemplate_Click(object sender, RoutedEventArgs e)
    {
        string name = LocalTemplates.Text.Trim();
        if (name.Length == 0) { ShowStatus(EngineLocalization.Get("请输入模板名称。"), isError: true); return; }
        if (!TryReadJson(out string json)) return;
        TryTemplateOperation(() =>
        {
            var existing = templates.List(LocalTemplateKind).FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (existing.SchemaVersion != TemplateVersion) throw new InvalidOperationException("当前版本无法更新该曝光模板。");
                if (MessageBox.Show(this, EngineLocalization.Format($"要覆盖模板“{existing.Name}”吗？"), Title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                if (!templates.TryUpdate(LocalTemplateKind, existing, existing.Name, TemplateVersion, json))
                    throw new InvalidOperationException("模板已更改，请重新载入后保存。");
                name = existing.Name;
            }
            else if (!templates.TryInsertDocuments(LocalTemplateKind, name, TemplateVersion, (documents, insert) =>
            {
                if (documents.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))) return false;
                insert(json);
                return true;
            }, static () => true))
                throw new InvalidOperationException("模板名称已存在，请重新选择后保存。");
            RefreshTemplates(name);
            ShowStatus(EngineLocalization.Get("已保存到本地模板。"));
        });
    }

    private void TryTemplateOperation(Action operation)
    {
        try { operation(); }
        catch (Exception error) { ShowStatus(error.Message, isError: true); }
    }

    private bool TryOpenForm(string status = "")
    {
        if (!LocalAutoExposureConfigurationDraft.TryCreate(JsonText.Text, out var next, out string error))
        {
            ShowStatus(error, isError: true);
            return false;
        }
        draft = next;
        BasicForm.Content = SettingsPropertyPresenter.Create(draft, BasicProperties);
        AdvancedForm.Content = SettingsPropertyPresenter.Create(draft, AdvancedProperties);
        SetMode(false);
        if (draft.TryGetJson(out _, out error)) ShowStatus(status);
        else ShowStatus(error, isError: true);
        return true;
    }

    private void SetMode(bool useJson)
    {
        jsonMode = useJson;
        FormMode.IsChecked = !useJson;
        JsonMode.IsChecked = useJson;
        FormScroll.Visibility = useJson ? Visibility.Collapsed : Visibility.Visible;
        JsonText.Visibility = useJson ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FormMode_Click(object sender, RoutedEventArgs e)
    {
        if (jsonMode && !TryOpenForm()) SetMode(true);
    }

    private void JsonMode_Click(object sender, RoutedEventArgs e)
    {
        if (jsonMode) return;
        if (!TryReadJson(out string json)) { SetMode(false); return; }
        JsonText.Text = json;
        SetMode(true);
    }

    private void UseDevice_Click(object sender, RoutedEventArgs e)
    {
        // Restoring the camera's base settings is explicit even when a first local template exists.
        followsDevice = !editingCamera;
        LocalTemplates.SelectedIndex = -1;
        JsonText.Text = deviceJson;
        TryOpenForm(EngineLocalization.Get(editingCamera ? "已载入基础参数。" : "载入设备参数，点击应用后恢复跟随设备。"));
    }

    internal bool TryGetConfiguration(out string json)
    {
        if (!TryReadJson(out json)) return false;
        if (followsDevice && LocalAutoExposureConfigurationDraft.TryCreate(deviceJson, out var inherited, out _)
            && inherited.TryGetJson(out string inheritedJson, out _) && json == inheritedJson) json = string.Empty;
        return true;
    }

    private bool TryReadJson(out string json)
    {
        json = string.Empty;
        var candidate = draft;
        if (jsonMode)
        {
            if (!LocalAutoExposureConfigurationDraft.TryCreate(JsonText.Text, out candidate, out string parseError))
            {
                ShowStatus(parseError, isError: true);
                return false;
            }
        }
        else
        {
            var advancedForm = (UIElement)AdvancedForm.Content;
            var inputs = Descendants((UIElement)BasicForm.Content).Concat(Descendants(advancedForm)).OfType<TextBox>();
            foreach (TextBox box in inputs)
            {
                var binding = box.GetBindingExpression(TextBox.TextProperty);
                if (binding?.IsDirty == true) binding.UpdateSource();
                if (!Validation.GetHasError(box)) continue;

                if (advancedForm.IsAncestorOf(box)) AdvancedSection.IsExpanded = true;
                box.Focus();
                ShowStatus(EngineLocalization.Get("请修正输入框中的无效数值。"), isError: true);
                return false;
            }
        }
        if (!candidate!.TryGetJson(out json, out string error))
        {
            ShowStatus(error, isError: true);
            return false;
        }
        ShowStatus(string.Empty);
        return true;
    }

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        if (TryGetConfiguration(out _)) ShowStatus(EngineLocalization.Get("配置有效。"));
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetConfiguration(out string json)) return;
        ResultJson = json;
        DialogResult = true;
    }

    private void ShowStatus(string message, bool isError = false)
    {
        StatusText.Text = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "EditorSyntaxErrorBrush" : "SecondaryTextBrush");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
