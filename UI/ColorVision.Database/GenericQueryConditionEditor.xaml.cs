#pragma warning disable CA1863
using ColorVision.Common.Utilities;
using ColorVision.Themes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Labels = ColorVision.Database.Properties.Resources;
using static ColorVision.Database.GenericQueryConditionSupport;

namespace ColorVision.Database;

internal partial class GenericQueryConditionEditor : UserControl
{
    internal QueryCondition Condition { get; }
    internal Control ValueEditor => (Control)ValueHost.Content;
    internal bool HasInvalidDate { get; private set; }
    private bool _updating;
    internal event EventHandler? Changed;
    internal event EventHandler? RemoveRequested;

    internal GenericQueryConditionEditor(QueryCondition condition, IReadOnlyList<KeyValuePair<string, PropertyInfo>> fields, bool quick)
    {
        Condition = condition;
        InitializeComponent();
        if (quick)
        {
            FieldHost.Visibility = RemoveButton.Visibility = Visibility.Collapsed;
            QuickLabel.Visibility = Visibility.Visible;
            QuickLabel.Text = GetDisplayName(condition.Property!);
            QuickLabel.ToolTip = GetColumnName(condition.Property!);
        }
        else
        {
            InitializeFieldSearch(fields);
            RemoveButton.Click += (_, _) => RemoveRequested?.Invoke(this, EventArgs.Empty);
        }
        RefreshEditors();
        OperatorBox.SelectionChanged += (_, _) =>
        {
            if (!_updating && OperatorBox.SelectedValue is QueryOperator op)
            {
                Condition.Operator = op;
                NotifyChanged();
            }
        };
    }

    internal void FocusInput(bool openList = false)
    {
        if (!IsLoaded)
        {
            Dispatcher.BeginInvoke(() => { if (IsLoaded) FocusInput(openList); }, System.Windows.Threading.DispatcherPriority.Input);
            return;
        }
        BringIntoView();
        var target = Condition.Property == null ? FieldEditor : ValueEditor;
        target.Focus();
        if (target is TextBox text) text.SelectAll();
        if (openList && target == FieldEditor) FieldEditor.IsDropDownOpen = true;
    }

    internal void ShowError(string error)
    {
        ErrorText.Text = error;
        ErrorText.Visibility = Visibility.Visible;
        FocusInput();
    }

    private void NotifyChanged()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshEditors()
    {
        string name = Condition.Property == null ? Labels.DB_SelectFilterField : GetDisplayName(Condition.Property);
        HasInvalidDate = false;
        var operators = Condition.Property == null ? [] : GetOperatorOptions(Condition.Property.PropertyType);
        OperatorBox.ItemsSource = operators;
        OperatorBox.SelectedValue = Condition.Operator;
        OperatorBox.IsEnabled = Condition.Property != null;
        ValueHint.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(OperatorBox, string.Format(Labels.DB_FilterOperatorAutomationName, name));
        AutomationProperties.SetName(RemoveButton, string.Format(Labels.DB_RemoveNamedCondition, name));
        ValueHost.Content = Condition.Property == null ? new TextBox { MinHeight = 32, IsEnabled = false } : CreateValueEditor(name);
    }

    private void InitializeFieldSearch(IReadOnlyList<KeyValuePair<string, PropertyInfo>> fields)
    {
        // Each editable row has its own filtered view.
        var options = fields.Select(item => new KeyValuePair<string, PropertyInfo>(
            item.Key == item.Value.Name ? item.Key : $"{item.Key} ({item.Value.Name})", item.Value)).ToList();
        var view = new ListCollectionView(options);
        FieldEditor.ItemsSource = view;
        FieldEditor.SelectedValue = Condition.Property;
        FieldHint.Visibility = Condition.Property == null ? Visibility.Visible : Visibility.Collapsed;

        void ChangeField(PropertyInfo? property, string input)
        {
            Condition.FieldInputText = input;
            FieldHint.Visibility = property == null && input.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (Condition.Property != property)
            {
                Condition.Property = property;
                Condition.InputText = null;
                Condition.Value = null;
                Condition.Operator = property == null ? QueryOperator.Equal : GetOperatorOptions(property.PropertyType)[0].Value;
                RefreshEditors();
            }
            FieldEditor.ToolTip = property == null ? Labels.DB_SearchFilterField : GetColumnName(property);
            NotifyChanged();
        }

        FieldEditor.SelectionChanged += (_, _) =>
        {
            if (_updating || FieldEditor.SelectedValue is not PropertyInfo property) return;
            _updating = true;
            try { ChangeField(property, string.Empty); }
            finally { _updating = false; }
        };

        FieldEditor.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, e) =>
        {
            if (_updating || e.OriginalSource is not TextBox textBox) return;
            string search = textBox.Text;
            if (FieldEditor.SelectedItem is KeyValuePair<string, PropertyInfo> selected && search == selected.Key) return;
            _updating = true;
            try
            {
                int caret = textBox.CaretIndex;
                FieldEditor.SelectedIndex = -1;
                ChangeField(null, search);
                view.Filter = item => item is KeyValuePair<string, PropertyInfo> option && MatchesField(option, search);
                FieldEditor.Text = search;
                textBox.CaretIndex = Math.Min(caret, search.Length);
                if (FieldEditor.IsLoaded && FieldEditor.IsKeyboardFocusWithin)
                    FieldEditor.IsDropDownOpen = true;
            }
            finally { _updating = false; }
        }));

        FieldEditor.DropDownOpened += (_, _) =>
        {
            if (Condition.Property != null) view.Filter = null;
        };
        FieldEditor.DropDownClosed += (_, _) =>
        {
            if (Condition.Property != null && FieldEditor.IsKeyboardFocusWithin) ValueEditor.Focus();
        };
        FieldEditor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                if (Condition.Property == null && view.Count == 1) FieldEditor.SelectedIndex = 0;
                if (Condition.Property != null)
                {
                    FieldEditor.IsDropDownOpen = false;
                    ValueEditor.Focus();
                }
                // Confirm the field without also triggering the dialog's default button.
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && FieldEditor.IsDropDownOpen)
            {
                FieldEditor.IsDropDownOpen = false;
                e.Handled = true;
            }
        };
    }

    private Control CreateValueEditor(string name)
    {
        var type = Nullable.GetUnderlyingType(Condition.Property!.PropertyType) ?? Condition.Property.PropertyType;
        Control editor;
        if (type.IsEnum || type == typeof(bool))
        {
            var options = new List<QueryValueOption> { new(null, Labels.DB_AnyValue) };
            if (type.IsEnum)
                options.AddRange(Enum.GetValues(type).Cast<Enum>().Select(v => new QueryValueOption(v, v.ToDescription())));
            else
                options.AddRange([new(true, Labels.DB_BooleanTrue), new(false, Labels.DB_BooleanFalse)]);
            var box = new ComboBox
            {
                DisplayMemberPath = nameof(QueryValueOption.DisplayName),
                SelectedValuePath = nameof(QueryValueOption.Value),
                ItemsSource = options,
                IsSynchronizedWithCurrentItem = false,
                SelectedIndex = options.FindIndex(v => Equals(v.Value, Condition.Value))
            };
            box.SelectionChanged += (_, _) => { Condition.Value = box.SelectedValue; NotifyChanged(); };
            editor = box;
        }
        else if (type == typeof(DateTime))
        {
            var picker = new DatePicker { SelectedDate = Condition.Value as DateTime? };
            picker.SelectedDateChanged += (_, _) =>
            {
                HasInvalidDate = false;
                Condition.Value = picker.SelectedDate;
                NotifyChanged();
            };
            picker.DateValidationError += (_, _) =>
            {
                picker.SelectedDate = null;
                HasInvalidDate = true;
                NotifyChanged();
            };
            editor = picker;
        }
        else
        {
            var text = new TextBox { Text = Condition.InputText ?? string.Empty };
            InputKeyboardNavigation.SetEnterMovesFocus(text, false);
            void UpdateHint() => ValueHint.Visibility = text.Text.Length == 0 && !text.IsKeyboardFocusWithin
                ? Visibility.Visible : Visibility.Collapsed;
            text.IsKeyboardFocusWithinChanged += (_, _) => UpdateHint();
            text.TextChanged += (_, _) => { Condition.InputText = text.Text; UpdateHint(); NotifyChanged(); };
            UpdateHint();
            editor = text;
        }

        editor.MinHeight = 32;
        editor.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(editor, string.Format(Labels.DB_FilterValueAutomationName, name));
        return editor;
    }
}
