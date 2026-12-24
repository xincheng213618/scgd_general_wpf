using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ColorVision.Themes.Controls;
using ColorVision.UI;
using ColorVision.Common.Utilities;

namespace ColorVision.Engine.Services.Devices.Algorithm
{
    public sealed class DisplayAlgorithmConfigurationBuilder
    {
        internal bool ShowTemplateLabels { get; init; } = true;

        public FrameworkElement Build(DisplayAlgorithmConfigBase configuration) => Build(configuration, includeImagePath: true);

        internal FrameworkElement Build(DisplayAlgorithmConfigBase configuration, bool includeImagePath)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            StackPanel panel = new();
            BuildObject(configuration, panel, 0, includeImagePath);
            return panel;
        }

        private void BuildObject(
            object source,
            Panel panel,
            int depth,
            bool includeImagePath = true)
        {
            var properties = source.GetType()
                .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property =>
                    property.CanRead &&
                    (includeImagePath || property.Name != nameof(DisplayAlgorithmConfigBase.ImageFilePath)) &&
                    (property.CanWrite || property.GetValue(source) is DisplayAlgorithmTemplateSelection) &&
                    property.GetIndexParameters().Length == 0 &&
                    (property.GetCustomAttribute<BrowsableAttribute>()?.Browsable ?? true))
                .OrderBy(property => property.GetCustomAttribute<DisplayAttribute>()?.GetOrder() ?? int.MaxValue)
                .ThenBy(property => property.MetadataToken);

            foreach (PropertyInfo property in properties)
            {
                FrameworkElement? editor = CreateEditor(source, property, depth);
                if (editor == null)
                {
                    continue;
                }

                ApplyVisibility(editor, source, property);
                panel.Children.Add(editor);
            }
        }

        private FrameworkElement? CreateEditor(
            object source,
            PropertyInfo property,
            int depth)
        {
            object? value = property.GetValue(source);
            if (value is DisplayAlgorithmTemplateSelection selection)
            {
                return CreateTemplateEditor(selection, ShowTemplateLabels);
            }

            if (property.GetCustomAttribute<DisplayAlgorithmFileAttribute>() is DisplayAlgorithmFileAttribute fileAttribute)
            {
                return CreateFileEditor(source, property, fileAttribute);
            }

            Type propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (propertyType == typeof(bool))
            {
                return CreateBooleanEditor(source, property);
            }

            if (propertyType.IsEnum)
            {
                return CreateEnumEditor(source, property, propertyType);
            }

            if (propertyType == typeof(string) ||
                propertyType == typeof(byte) ||
                propertyType == typeof(short) ||
                propertyType == typeof(int) ||
                propertyType == typeof(long) ||
                propertyType == typeof(float) ||
                propertyType == typeof(double) ||
                propertyType == typeof(decimal))
            {
                return CreateTextEditor(source, property);
            }

            if (typeof(ICommand).IsAssignableFrom(propertyType) &&
                value is ICommand command &&
                property.GetCustomAttribute<CommandDisplayAttribute>() is CommandDisplayAttribute commandDisplay)
            {
                return CreateRow(string.Empty, new Button
                {
                    Content = PropertyEditorHelper.GetLocalizedString(PropertyEditorHelper.GetResourceManager(source), commandDisplay.DisplayName),
                    Command = command,
                    HorizontalAlignment = HorizontalAlignment.Left
                });
            }

            if (value != null && propertyType.IsClass && propertyType != typeof(Type) && depth < 3)
            {
                StackPanel nestedPanel = new();
                BuildObject(value, nestedPanel, depth + 1);
                if (nestedPanel.Children.Count == 0)
                {
                    return null;
                }

                return new Expander
                {
                    Header = GetDisplayName(source, property),
                    IsExpanded = true,
                    Content = nestedPanel,
                    Margin = new Thickness(depth * 8, 2, 0, 2)
                };
            }

            return null;
        }

        private static FrameworkElement CreateTemplateEditor(DisplayAlgorithmTemplateSelection selection, bool showLabel)
        {
            ComboBox comboBox = new()
            {
                Height = 24,
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = selection.ItemsSource,
                DisplayMemberPath = "Key",
                SelectedValuePath = "Value"
            };
            System.Windows.Automation.AutomationProperties.SetName(comboBox, selection.DisplayName);
            comboBox.SetResourceReference(FrameworkElement.StyleProperty, "ComboBox.Small");
            comboBox.SetBinding(
                System.Windows.Controls.Primitives.Selector.SelectedIndexProperty,
                CreateBinding(selection, nameof(selection.SelectedIndex)));

            Button editButton = new()
            {
                Command = selection.EditCommand,
                ToolTip = selection.DisplayName
            };
            editButton.SetResourceReference(FrameworkElement.StyleProperty, "CV.Button.SettingsIcon");
            System.Windows.Automation.AutomationProperties.SetName(editButton, selection.DisplayName);

            Grid row = CreateRow(showLabel ? selection.DisplayName : null, comboBox, editButton);
            var missing = new TextBlock
            {
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 24, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var hint = new Binding(nameof(selection.MissingMessage)) { Source = selection };
            if (showLabel)
            {
                // Never auto-select an optional ROI. A missing saved template still takes precedence over the placeholder.
                hint.TargetNullValue = Properties.Resources.TemplateBrowserNoSelection;
                missing.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
                missing.Style = new Style(typeof(TextBlock))
                {
                    Setters = { new Setter(UIElement.VisibilityProperty, Visibility.Collapsed) },
                    Triggers =
                    {
                        new DataTrigger
                        {
                            Binding = new Binding(nameof(comboBox.SelectedIndex)) { Source = comboBox }, Value = -1,
                            Setters = { new Setter(UIElement.VisibilityProperty, Visibility.Visible) }
                        }
                    }
                };
            }
            missing.SetBinding(TextBlock.TextProperty, hint);
            comboBox.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(selection.MissingMessage)) { Source = selection, TargetNullValue = selection.DisplayName });
            Grid.SetColumn(missing, 1);
            row.Children.Add(missing);
            return row;
        }

        private static FrameworkElement CreateFileEditor(
            object source,
            PropertyInfo property,
            DisplayAlgorithmFileAttribute attribute)
        {
            string? label = property.Name == nameof(DisplayAlgorithmConfigBase.ImageFilePath) ? null : GetDisplayName(source, property);
            var textBox = new FilePathTextBox();
            textBox.SetResourceReference(FrameworkElement.StyleProperty, "CV.DeviceControl.FilePath");
            textBox.SetBinding(TextBox.TextProperty, CreateBinding(source, property.Name));
            System.Windows.Automation.AutomationProperties.SetName(textBox, label ?? Properties.Resources.Image);
            Button browseButton = new()
            {
                Content = "...",
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                ToolTip = ColorVision.Themes.Properties.Resources.Upload_SelectFile
            };
            System.Windows.Automation.AutomationProperties.SetName(browseButton, ColorVision.Themes.Properties.Resources.Upload_SelectFile);
            browseButton.Click += (_, _) =>
            {
                Microsoft.Win32.OpenFileDialog dialog = new()
                {
                    Filter = string.IsNullOrWhiteSpace(attribute.Filter)
                        ? ColorVision.Engine.Services.ServicesHelper.ImageFileDialogFilter
                        : attribute.Filter,
                    RestoreDirectory = true
                };

                string? currentPath = property.GetValue(source) as string;
                if (OpenFilePicker.ShowDialog(dialog, Window.GetWindow(browseButton), currentPath, "DisplayAlgorithm") is string selectedPath)
                {
                    property.SetValue(source, selectedPath);
                    textBox.SetCurrentValue(TextBox.TextProperty, selectedPath);
                }
            };

            return CreateRow(label, textBox, browseButton);
        }

        private static FrameworkElement CreateBooleanEditor(object source, PropertyInfo property)
        {
            CheckBox checkBox = new()
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            checkBox.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, CreateBinding(source, property.Name));
            return CreateRow(GetDisplayName(source, property), checkBox);
        }

        private static FrameworkElement CreateEnumEditor(object source, PropertyInfo property, Type enumType)
        {
            var resources = PropertyEditorHelper.GetResourceManager(source);
            var enumResources = PropertyEditorHelper.GetResourceManager(enumType);
            ComboBox comboBox = new()
            {
                MinWidth = 0,
                ItemsSource = Enum.GetValues(enumType).Cast<Enum>().Select(value =>
                    new KeyValuePair<Enum, string>(value,
                        resources?.GetString(value.ToString(), CultureInfo.CurrentUICulture)
                        ?? enumResources?.GetString(value.ToString(), CultureInfo.CurrentUICulture)
                        ?? PropertyEditorHelper.GetLocalizedString(enumResources, value.ToDescription()))).ToList(),
                DisplayMemberPath = "Value",
                SelectedValuePath = "Key"
            };
            comboBox.SetResourceReference(FrameworkElement.StyleProperty, "ComboBox.Small");
            comboBox.SetBinding(
                System.Windows.Controls.Primitives.Selector.SelectedValueProperty,
                CreateBinding(source, property.Name));
            return CreateRow(GetDisplayName(source, property), comboBox);
        }

        private static FrameworkElement CreateTextEditor(object source, PropertyInfo property)
        {
            TextBox textBox = new() { MinWidth = 0 };
            textBox.SetResourceReference(FrameworkElement.StyleProperty, "TextBox.Small");
            textBox.SetBinding(TextBox.TextProperty, CreateBinding(source, property.Name));
            return CreateRow(GetDisplayName(source, property), textBox);
        }

        private static Grid CreateRow(string? label, FrameworkElement editor, Button? action = null)
        {
            Grid row = new() { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(label == null ? 0 : 110) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            if (!string.IsNullOrEmpty(label))
            {
                row.Children.Add(new TextBlock
                {
                    Text = label,
                    ToolTip = label,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }

            Grid.SetColumn(editor, 1);
            row.Children.Add(editor);
            if (action != null)
            {
                action.Margin = new Thickness(5, 0, 0, 0);
                Grid.SetColumn(action, 2);
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(action);
            }
            return row;
        }

        private static Binding CreateBinding(object source, string propertyName)
        {
            return new Binding(propertyName)
            {
                Source = source,
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
                ValidatesOnExceptions = true,
                NotifyOnValidationError = true
            };
        }

        private static string GetDisplayName(object source, PropertyInfo property)
        {
            return PropertyEditorHelper.GetDisplayName(PropertyEditorHelper.GetResourceManager(source), property);
        }

        private static void ApplyVisibility(FrameworkElement editor, object source, PropertyInfo property)
        {
            PropertyVisibilityAttribute? attribute = property.GetCustomAttribute<PropertyVisibilityAttribute>();
            if (attribute == null)
            {
                return;
            }

            Binding binding = new(attribute.PropertyName)
            {
                Source = source,
                Mode = BindingMode.OneWay,
                Converter = DisplayAlgorithmVisibilityConverter.Instance,
                ConverterParameter = attribute
            };
            editor.SetBinding(UIElement.VisibilityProperty, binding);
        }

        private sealed class DisplayAlgorithmVisibilityConverter : IValueConverter
        {
            public static DisplayAlgorithmVisibilityConverter Instance { get; } = new();

            public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            {
                PropertyVisibilityAttribute attribute = (PropertyVisibilityAttribute)parameter;
                bool visible = attribute.ExpectedValue == null
                    ? value is true
                    : Equals(value, attribute.ExpectedValue);
                if (attribute.IsInverted)
                {
                    visible = !visible;
                }
                return visible ? Visibility.Visible : Visibility.Collapsed;
            }

            public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            {
                throw new NotSupportedException();
            }
        }
    }
}
