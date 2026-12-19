using ColorVision.UI;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace ProjectARVRPro.Process;

public partial class OtherSettingsPanel : UserControl
{
    private readonly List<TextBox> _textInputs = [];

    public OtherSettingsPanel() : this(ProjectARVRProConfig.Instance, () => ConfigService.Instance.Save<ProjectARVRProConfig>()) { }

    internal OtherSettingsPanel(ProjectARVRProConfig config, Action persist)
    {
        InitializeComponent();
        foreach (PropertyInfo property in PropertyEditorHelper.GetEditableProperties(typeof(ProjectARVRProConfig))
            .Where(property => property.GetCustomAttribute<CategoryAttribute>()?.Category == "LUX协议"))
        {
            var editor = PropertyEditorHelper.GenProperties(property, config);
            FrameworkElement input = editor.Children.OfType<FrameworkElement>().First(child => child is TextBox or ComboBox);
            DependencyProperty target = input is TextBox ? TextBox.TextProperty : Selector.SelectedValueProperty;
            Binding binding = PropertyEditorHelper.CreateTwoWayBinding(config, property,
                input is TextBox ? UpdateSourceTrigger.LostFocus : UpdateSourceTrigger.PropertyChanged);
            binding.StringFormat = input.GetBindingExpression(target)?.ParentBinding.StringFormat;
            binding.ValidationRules.Add(new LuxSettingValidationRule(config, property.Name));
            binding.NotifyOnSourceUpdated = true;
            object? savedValue = property.GetValue(config);
            input.SourceUpdated += (_, _) =>
            {
                if (Equals(savedValue, property.GetValue(config))) return;
                try
                {
                    persist();
                    savedValue = property.GetValue(config);
                    StatusText.Text = string.Empty;
                }
                catch (Exception ex)
                {
                    property.SetValue(config, savedValue);
                    StatusText.Text = DisplayText.Format($"保存失败：{ex.Message}");
                }
            };
            input.SetBinding(target, binding);
            if (input is TextBox textBox) _textInputs.Add(textBox);
            PlaceEditor(property, editor, input);
        }
    }

    private void PlaceEditor(PropertyInfo property, DockPanel editor, FrameworkElement input)
    {
        var label = editor.Children.OfType<TextBlock>().First();
        (Panel panel, int column, string title) = property.Name switch
        {
            nameof(ProjectARVRProConfig.LuxVidCameraCode) => (MeasurementFields, 0, DisplayText.Get("相机")),
            nameof(ProjectARVRProConfig.LuxVidMode) => (MeasurementFields, 2, DisplayText.Get("测量方式")),
            nameof(ProjectARVRProConfig.LuxVidUnit) => (OutputFields, 0, DisplayText.Get("输出单位")),
            nameof(ProjectARVRProConfig.LuxVidMin) => (OutputFields, 2, DisplayText.Get("下限")),
            nameof(ProjectARVRProConfig.LuxVidMax) => (OutputFields, 4, DisplayText.Get("上限")),
            nameof(ProjectARVRProConfig.LuxVidFix) => (CorrectionFields, 0, DisplayText.Get("修正系数 K")),
            nameof(ProjectARVRProConfig.LuxVidB) => (CorrectionFields, 2, DisplayText.Get("修正偏移 B (D)")),
            _ => ((Panel)DeviceFields, 0, label.Text)
        };

        label.Text = title;
        label.MinWidth = 0;
        label.Margin = new Thickness(0, 0, 0, 6);
        DockPanel.SetDock(label, Dock.Top);
        AutomationProperties.SetLabeledBy(input, label);
        input.Margin = new Thickness(0);
        input.Width = double.NaN;
        input.MinWidth = 0;
        input.MinHeight = 32;
        input.HorizontalAlignment = HorizontalAlignment.Stretch;
        editor.Margin = new Thickness(0);
        editor.LastChildFill = true;
        Grid.SetColumn(editor, column);
        panel.Children.Add(editor);
    }

    internal void CommitPendingEdits()
    {
        foreach (var input in _textInputs)
            input.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }

    private sealed class LuxSettingValidationRule(object source, string property) : ValidationRule(ValidationStep.ConvertedProposedValue, false)
    {
        public override ValidationResult Validate(object value, CultureInfo cultureInfo) =>
            ProjectSettingsSession.ValidateValue(source, property, value) is { } error ? new(false, error) : ValidationResult.ValidResult;
    }
}
