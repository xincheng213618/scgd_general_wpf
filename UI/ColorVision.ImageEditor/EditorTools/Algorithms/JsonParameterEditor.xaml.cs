using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Rendering;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

/// <summary>Form/JSON switch, field layout and validation shared by the workbench and independent editors.</summary>
internal abstract partial class JsonParameterEditor : UserControl
{
    private readonly Dictionary<string, (Control Input, TextBlock Error)> _fields = [];
    private TextBlock? _message;
    private bool _standalone;
    protected bool EditingJson => JsonText.Visibility == Visibility.Visible;
    internal string ConfigurationJson { get; private set; } = "";
    internal string ValidationMessage => _message?.Text ?? Get("参数无效");

    protected JsonParameterEditor()
    {
        InitializeComponent();
        if (HighlightingManager.Instance.GetDefinition("JavaScript") is { } syntax)
            JsonText.TextArea.TextView.LineTransformers.Add(new JsonColorizer(JsonText, syntax));
        JsonText.TextArea.SetResourceReference(TextArea.SelectionBrushProperty, "EditorSelectionBrush");
        JsonText.TextArea.SetResourceReference(TextArea.SelectionForegroundProperty, "EditorSelectionForegroundBrush");
        JsonText.TextChanged += (_, _) =>
        {
            if (!EditingJson) return;
            ClearMessage();
            OnJsonEdited();
        };
    }

    // AvalonEdit's built-in colors assume a white background, including in the dark theme.
    private sealed class JsonColorizer(FrameworkElement editor, IHighlightingDefinition syntax) : HighlightingColorizer(syntax)
    {
        protected override void ApplyColorToElement(VisualLineElement element, HighlightingColor color)
        {
            string key = color.Name switch
            {
                "String" => "EditorSyntaxStringBrush",
                "Number" or "Digits" => "EditorSyntaxNumberBrush",
                _ => "EditorSyntaxKeywordBrush"
            };
            if (editor.TryFindResource(key) is Brush brush) element.TextRunProperties.SetForegroundBrush(brush);
            else base.ApplyColorToElement(element, color);
        }
    }

    protected void InitializeEditor(string json, string hint, bool standalone = false)
    {
        _standalone = standalone;
        Hint.Text = hint;
        JsonText.MaxHeight = standalone ? 520 : 260;
        JsonText.Text = json;
        LoadForm();
    }

    protected virtual void OnJsonEdited() { }
    protected abstract bool TryBuildForm(string json);
    protected abstract bool TryRead(out string json);

    private void Header_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Translated actions can leave less than a word's width for the hint in a narrow pane.
        bool separateLine = e.NewSize.Width - Actions.DesiredSize.Width < 128;
        Grid.SetColumnSpan(Hint, separateLine ? 2 : 1);
        Grid.SetRow(Hint, separateLine ? 1 : 0);
        Hint.Margin = separateLine ? new Thickness(0, 4, 0, 0) : default;
    }

    private void LoadForm()
    {
        ClearMessage();
        if (!TryBuildForm(JsonText.Text))
        {
            SetMode(true);
            return;
        }
        SetMode(false);
        TryApply();
    }

    protected void ResetFields()
    {
        _fields.Clear();
        BasicForm.Children.Clear();
        AdvancedForm.Children.Clear();
        JudgmentForm.Children.Clear();
    }

    protected void AddField(Panel group, string key, string caption, Control input, string? description = null)
    {
        var label = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");
        input.MinWidth = 0;
        input.Margin = new Thickness(5, 0, 0, 0);
        input.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(input, caption);
        var row = new Grid { Margin = new Thickness(0, 2, 0, 3) };
        bool showHelp = _standalone && !string.IsNullOrWhiteSpace(description) && description != key;
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MaxWidth = _standalone ? 350 : 110 });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        if (showHelp)
        {
            var hint = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 2, 4, 2) };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            row.Children.Add(new StackPanel { Children = { label, hint } });
        }
        else row.Children.Add(label);
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        group.Children.Add(row);
        if (!string.IsNullOrWhiteSpace(description))
        {
            label.ToolTip = input.ToolTip = description;
            AutomationProperties.SetHelpText(input, description);
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 4) };
        group.Children.Add(error);
        _fields.Add(key, (input, error));
    }

    private void SetMode(bool json)
    {
        JsonMode.IsChecked = json;
        JsonText.Visibility = json ? Visibility.Visible : Visibility.Collapsed;
        Form.Visibility = json ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ChangeMode(object sender, RoutedEventArgs e)
    {
        if (EditingJson) LoadForm();
        else if (TryApply())
        {
            JsonText.Text = ConfigurationJson;
            SetMode(true);
        }
        else JsonMode.IsChecked = false;
    }

    internal bool TryApply()
    {
        ClearMessage();
        if (!TryRead(out string json)) return false;
        ConfigurationJson = json;
        return true;
    }

    protected bool Invalid(string message, string? property = null)
    {
        if (EditingJson || property == null || !_fields.TryGetValue(property, out var field)) ShowMessage(Status, message);
        else
        {
            if (field.Input.IsDescendantOf(AdvancedForm)) AdvancedSection.IsExpanded = true;
            if (field.Input.IsDescendantOf(JudgmentForm)) JudgmentSection.IsExpanded = true;
            ShowMessage(field.Error, message);
            field.Input.Focus();
            if (field.Input is TextBox box) box.SelectAll();
            field.Error.BringIntoView();
        }
        return false;
    }

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        if (TryApply()) ShowMessage(Status, Get("配置有效。"), "PrimaryBrush");
    }

    protected void ClearMessage()
    {
        if (_message != null) _message.Visibility = Visibility.Collapsed;
        _message = null;
    }

    private void ShowMessage(TextBlock target, string text, string brush = "EditorSyntaxErrorBrush")
    {
        _message = target;
        target.Text = text;
        target.SetResourceReference(TextBlock.ForegroundProperty, brush);
        target.Visibility = Visibility.Visible;
        UpdateLayout();
        target.BringIntoView();
    }
}
