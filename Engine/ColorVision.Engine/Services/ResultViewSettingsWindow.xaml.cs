using ColorVision.Engine.Services.Devices.Algorithm.Views;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Themes;
using ColorVision.UI;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.Engine.Services;

public partial class ResultViewSettingsWindow : Window
{
    private readonly PropertyEditSession _session;
    private readonly List<PropertyInfo> _properties = [];
    private readonly List<TextBox> _textInputs = [];

    internal ResultViewSettingsWindow(ViewConfigBase config)
    {
        _session = PropertyEditSession.Create(config, PropertyEditorEditMode.Transactional);
        PropertyEditorHelper.GetResourceManager(_session.EditableObject, EngineResources.ResourceManager);
        InitializeComponent();
        Title = TypeDescriptor.GetAttributes(config)[typeof(DisplayNameAttribute)] is DisplayNameAttribute name && !name.IsDefaultAttribute()
            ? name.DisplayName
            : EngineLocalization.Get("视图设置");
        this.ApplyCaption();

        AddRows(nameof(ViewConfigBase.AutoRefreshView));

        if (config is ViewAlgorithmConfig)
            AddRows(nameof(ViewAlgorithmConfig.AutoSaveSideData), nameof(ViewAlgorithmConfig.SaveSideDataDirPath));

        if (config is ViewSpectrumConfig)
            AddRows(nameof(ViewSpectrumConfig.IsShowSpectrumFill), nameof(ViewSpectrumConfig.IsShowColorRendering),
                nameof(ViewSpectrumConfig.OverexposureThreshold), nameof(ViewSpectrumConfig.UnderexposureThreshold),
                nameof(ViewSpectrumConfig.EnableNegativeLuminanceGuard), nameof(ViewSpectrumConfig.MinLuminanceValue));
    }

    private void AddRows(params string[] propertyNames)
    {
        foreach (string propertyName in propertyNames)
        {
            PropertyInfo property = _session.EditableObject.GetType().GetProperty(propertyName)!;
            var editor = PropertyEditorHelper.GenProperties(property, _session.EditableObject);
            var label = editor.Children.OfType<TextBlock>().Single();
            editor.Children.Remove(label);
            editor.Margin = new Thickness(0);
            editor.VerticalAlignment = VerticalAlignment.Center;
            label.MinWidth = 0;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.TextWrapping = TextWrapping.Wrap;
            label.Margin = new Thickness(0, 0, 12, 0);
            foreach (Control control in editor.Children.OfType<Control>())
            {
                if (control is not (TextBox or ToggleButton)) continue;
                AutomationProperties.SetName(control, label.Text);
                control.ToolTip ??= label.ToolTip;
                if (label.ToolTip is string description)
                    AutomationProperties.SetHelpText(control, description);
                if (control is TextBox input)
                {
                    input.Width = property.PropertyType == typeof(string) ? 168 : 88;
                    input.MinWidth = 0;
                    input.MinHeight = 28;
                    input.Margin = new Thickness(0);
                    _textInputs.Add(input);
                }
            }

            var row = new DockPanel();
            DockPanel.SetDock(editor, Dock.Right);
            row.Children.Add(editor);
            row.Children.Add(label);
            SettingsRows.Children.Add(new Border
            {
                Style = (Style)FindResource("SettingsRow"),
                BorderThickness = new Thickness(0, SettingsRows.Children.Count == 0 ? 0 : 1, 0, 0),
                Child = row
            });
            _properties.Add(property);
        }
    }

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        _session.ResetToDefaults();
        foreach (TextBox input in _textInputs)
            input.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        ValidationMessage.Visibility = Visibility.Collapsed;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        foreach (TextBox input in _textInputs)
        {
            if (input.IsKeyboardFocusWithin)
                input.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (!Validation.GetHasError(input)) continue;

            ValidationMessage.Text = EngineLocalization.Get("ResultView_InvalidField");
            ValidationMessage.Visibility = Visibility.Visible;
            input.Focus();
            return;
        }

        if (_session.EditableObject is ViewSpectrumConfig spectrum &&
            !ViewSpectrumConfig.AreExposureThresholdsValid(spectrum.UnderexposureThreshold, spectrum.OverexposureThreshold))
        {
            ValidationMessage.Text = EngineLocalization.Get("Spectrum_InvalidExposureThresholds");
            ValidationMessage.Visibility = Visibility.Visible;
            return;
        }

        foreach (PropertyInfo property in _properties)
        {
            object? value = property.GetValue(_session.EditableObject);
            if (!Equals(value, property.GetValue(_session.Source)))
                property.SetValue(_session.Source, value);
        }

        DialogResult = true;
    }
}
