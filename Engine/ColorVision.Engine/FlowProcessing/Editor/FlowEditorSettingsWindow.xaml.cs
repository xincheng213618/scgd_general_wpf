using ColorVision.Themes;
using ColorVision.UI;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.Engine.FlowProcessing.Editor;

public partial class FlowEditorSettingsWindow : Window
{
    private static readonly string[] ColorFields =
    [
        nameof(FlowEditorSettings.CanvasColor), nameof(FlowEditorSettings.SurfaceColor),
        nameof(FlowEditorSettings.GridMajorColor), nameof(FlowEditorSettings.GridMinorColor),
        nameof(FlowEditorSettings.TextColor), nameof(FlowEditorSettings.SecondaryTextColor),
        nameof(FlowEditorSettings.BorderColor), nameof(FlowEditorSettings.AccentColor),
        nameof(FlowEditorSettings.SuccessColor), nameof(FlowEditorSettings.ErrorColor),
        nameof(FlowEditorSettings.WarningColor)
    ];

    private readonly PropertyEditSession session;
    private readonly FlowEditorSettings settings;
    private readonly FlowDisplayPreferenceStore viewPreferences;

    internal FlowEditorSettingsWindow(FlowEditorSettings settings, FlowDisplayPreferenceStore? viewPreferences = null)
    {
        this.settings = settings;
        this.viewPreferences = viewPreferences ?? FlowDisplayPreferenceStore.Default;
        session = PropertyEditSession.Create(settings, PropertyEditorEditMode.Immediate);
        InitializeComponent();
        this.ApplyCaption();
        DataContext = settings;
        PropertyChangedEventManager.AddHandler(settings, OnThemeModeChanged, nameof(FlowEditorSettings.ThemeMode));
        UpdateThemeChoices();
        RefreshColors();
    }

    private void ResetViewsToAdaptive_Click(object sender, RoutedEventArgs e) => ResetViews(useGraphByDefault: false);

    private void ResetViewsToGraph_Click(object sender, RoutedEventArgs e) => ResetViews(useGraphByDefault: true);

    private void ResetViews(bool useGraphByDefault)
    {
        bool saved = viewPreferences.TryResetAll(useGraphByDefault);
        ViewResetStatus.Text = EngineLocalization.Get(saved
            ? useGraphByDefault ? "Flow_ViewReset_GraphSuccess" : "Flow_ViewReset_AdaptiveSuccess"
            : "Flow_ViewReset_Failed");
        ViewResetStatus.SetResourceReference(TextBlock.ForegroundProperty, saved ? "CV.Text.Secondary" : "DangerBrush");
        ViewResetStatus.Visibility = Visibility.Visible;
    }

    private void ThemeChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: FlowEditorThemeMode mode })
            settings.ThemeMode = mode;
    }

    private void OnThemeModeChanged(object? sender, PropertyChangedEventArgs e) => UpdateThemeChoices();

    private void UpdateThemeChoices()
    {
        foreach (var button in ThemeChoices.Children.OfType<RadioButton>())
            button.IsChecked = Equals(button.Tag, settings.ThemeMode);
        CustomColorsSection.Visibility = settings.ThemeMode == FlowEditorThemeMode.Custom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshColors()
    {
        CustomColorFields.Children.Clear();
        foreach (string name in ColorFields)
        {
            var row = PropertyEditorHelper.GenProperties(session.EditableObject, name, Properties.Resources.ResourceManager);
            row.Margin = new Thickness(0, 0, 12, 6);
            row.MinHeight = 30;
            var label = row.Children.OfType<TextBlock>().Single();
            label.MinWidth = 0;
            label.Margin = new Thickness(0, 0, 6, 0);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.ToolTip ??= label.Text;

            var swatch = row.Children.OfType<Button>().Single();
            swatch.Width = 38;
            swatch.Height = 26;
            swatch.Padding = new Thickness(0);
            swatch.ToolTip = label.Text;
            AutomationProperties.SetName(swatch, label.Text);
            CustomColorFields.Children.Add(row);
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        session.Reset();
        RefreshAfterReset();
    }

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        session.ResetToDefaults();
        RefreshAfterReset();
    }

    private void RefreshAfterReset()
    {
        NodeCornerRadiusInput.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        CurvatureInput.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        RefreshColors();
        ValidationStatus.Visibility = Visibility.Collapsed;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;

        e.Handled = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || Dispatcher.HasShutdownStarted) return;

        foreach (var input in new[] { NodeCornerRadiusInput, CurvatureInput })
        {
            if (!Validation.GetHasError(input)) continue;

            e.Cancel = true;
            input.Focus();
            ValidationStatus.Text = Validation.GetErrors(input)[0].ErrorContent?.ToString();
            ValidationStatus.Visibility = Visibility.Visible;
            return;
        }
    }
    protected override void OnClosed(EventArgs e)
    {
        PropertyChangedEventManager.RemoveHandler(settings, OnThemeModeChanged, nameof(FlowEditorSettings.ThemeMode));
        base.OnClosed(e);
    }
}

public sealed class FlowEditorSettingRangeRule : ValidationRule
{
    public double Maximum { get; set; }
    public bool WholeNumber { get; set; }
    public string SettingName { get; set; } = string.Empty;

    public override ValidationResult Validate(object value, CultureInfo cultureInfo)
    {
        string? text = value as string;
        bool valid = WholeNumber
            ? int.TryParse(text, NumberStyles.Integer, cultureInfo, out int integer) && integer >= 0 && integer <= Maximum
            : double.TryParse(text, NumberStyles.Float, cultureInfo, out double number) && number >= 0 && number <= Maximum;
        return valid ? ValidationResult.ValidResult : new ValidationResult(false,
            EngineLocalization.Format($"{SettingName} 必须在 {0} 至 {Maximum} 范围内。"));
    }
}
