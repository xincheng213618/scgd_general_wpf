using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
#pragma warning disable CA1822,CA1859
using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Resources;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.ImageEditor
{
    public interface ICompactInspectorProvider
    {  
        IEnumerable<CompactInspectorItem> GetCompactInspectorItems();
    }

    public enum CompactInspectorEditorKind
    {
        Auto,
        Toggle,
        Number,
        Text,
        Brush,
        Enum,
    }

    public abstract class CompactInspectorItem
    {
        public int Order { get; init; }
        public string? ToolTip { get; init; }
    }

    public sealed class CompactInspectorPropertyItem : CompactInspectorItem
    {
        public required object Source { get; init; }
        public required string PropertyName { get; init; }
        public string? Label { get; init; }
        public object? Icon { get; init; }
        public object? CheckedIcon { get; init; }
        public bool ShowLabel { get; init; }
        public double Width { get; init; } = 52;
        public double ToggleMinWidth { get; init; } = 24;
        public double ToggleHeight { get; init; } = 20;
        public CompactInspectorEditorKind EditorKind { get; init; } = CompactInspectorEditorKind.Auto;
    }

    public static class CompactInspectorIcons
    {
        public static TextBlock CreateText(string text)
        {
            return CreateText(text, 11);
        }

        public static TextBlock CreateText(string text, double fontSize, bool useAccent = false)
        {
            TextBlock textBlock = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            };

            if (useAccent)
            {
                textBlock.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
            }

            return textBlock;
        }

        public static TextBlock CreateGlyph(string glyph)
        {
            return CreateGlyph(glyph, 12);
        }

        public static TextBlock CreateGlyph(string glyph, double fontSize, bool useAccent = false)
        {
            TextBlock textBlock = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            };

            if (useAccent)
            {
                textBlock.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
            }

            return textBlock;
        }
    }

    public sealed class CompactInspectorButtonItem : CompactInspectorItem
    {
        public string? Label { get; init; }
        public object? Icon { get; init; }
        public required ICommand Command { get; init; }
        public double Width { get; init; } = 28;
    }

    public sealed class CompactInspectorPresenter : IDisposable
    {
        private readonly EditorContext _context;

        public CompactInspectorPresenter(EditorContext context)
        {
            _context = context;
            _context.DrawEditorManager.CurrentChanged += DrawEditorManager_CurrentChanged;
            _context.SelectionVisual.SelectionChanged += SelectionVisual_SelectionChanged;
            Refresh();
        }

        private void DrawEditorManager_CurrentChanged(object? sender, EventArgs e)
        {
            Refresh();
        }

        private void SelectionVisual_SelectionChanged(object? sender, EventArgs e)
        {
            Refresh();
        }

        public void Refresh()
        {
            object? source = ResolveSource();
            List<CompactInspectorItem> items = ResolveItems(source)
                .OrderBy(item => item.Order)
                .ToList();

            if (source is DrawingVisualBase drawingVisual)
            {
                items.Add(new CompactInspectorButtonItem
                {
                    Order = 10_000,
                    Icon = CompactInspectorIcons.CreateText("⋯", 16),
                    Width = 26,
                    ToolTip = LocalizedText.Get("完整编辑"),
                    Command = new RelayCommand(_ =>
                    {
                        new PropertyEditorWindow(drawingVisual.BaseAttribute)
                        {
                            Owner = _context.OwnerWindow,
                            WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        }.ShowDialog();
                    })
                });
            }

            _context.SetCompactInspectorItems(items.Select(CompactInspectorElementFactory.CreateElement));
        }

        private object? ResolveSource()
        {
            if (_context.DrawEditorManager.Current is ICompactInspectorProvider currentToolProvider)
            {
                return currentToolProvider;
            }

            if (_context.DrawEditorManager.Current != null)
            {
                return null;
            }

            if (_context.SelectionVisual.PrimarySelectedVisual is { } selectedVisual)
            {
                return selectedVisual;
            }

            return null;
        }

        private IEnumerable<CompactInspectorItem> ResolveItems(object? source)
        {
            if (source is ICompactInspectorProvider provider)
            {
                return provider.GetCompactInspectorItems();
            }

            if (source is DrawingVisualBase drawingVisual && drawingVisual.BaseAttribute is ICompactInspectorProvider attributeProvider)
            {
                return attributeProvider.GetCompactInspectorItems();
            }

            return Array.Empty<CompactInspectorItem>();
        }

        public void Dispose()
        {
            _context.DrawEditorManager.CurrentChanged -= DrawEditorManager_CurrentChanged;
            _context.SelectionVisual.SelectionChanged -= SelectionVisual_SelectionChanged;
        }
    }

    internal static class CompactInspectorElementFactory
    {
        public static FrameworkElement CreateElement(CompactInspectorItem item)
        {
            return item switch
            {
                CompactInspectorPropertyItem propertyItem => CreatePropertyElement(propertyItem),
                CompactInspectorButtonItem buttonItem => CreateButtonElement(buttonItem),
                _ => new TextBlock { Text = "?" }
            };
        }

        private static FrameworkElement CreatePropertyElement(CompactInspectorPropertyItem item)
        {
            PropertyInfo? property = item.Source.GetType().GetProperty(item.PropertyName, BindingFlags.Public | BindingFlags.Instance);
            if (property == null || !property.CanRead || !property.CanWrite)
            {
                return CreateFallbackChip(item.Label ?? item.PropertyName, item.ToolTip);
            }

            CompactInspectorEditorKind editorKind = ResolveEditorKind(item.EditorKind, property.PropertyType);
            string toolTip = item.ToolTip ?? GetDisplayName(item.Source, property, item.Label);

            FrameworkElement element = editorKind switch
            {
                CompactInspectorEditorKind.Toggle => CreateToggleElement(item, toolTip),
                CompactInspectorEditorKind.Brush => CreateBrushElement(item, property, toolTip),
                CompactInspectorEditorKind.Number => CreateTextInputElement(item, toolTip, isNumber: true),
                CompactInspectorEditorKind.Text => CreateTextInputElement(item, toolTip, isNumber: false),
                CompactInspectorEditorKind.Enum => CreateEnumElement(item, property, toolTip),
                _ => CreateAutoElement(item, property, toolTip),
            };

            return WrapWithLabel(item, element, toolTip);
        }

        private static FrameworkElement CreateFallbackChip(string text, string? toolTip)
        {
            Border border = CreateChipBorder(toolTip);
            border.Child = new TextBlock
            {
                Text = text,
                Margin = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
            };
            return border;
        }

        private static FrameworkElement CreateButtonElement(CompactInspectorButtonItem item)
        {
            Button button = new Button
            {
                Width = item.Width,
                Height = 26,
                Padding = new Thickness(4, 0, 4, 0),
                Margin = new Thickness(0),
                MinWidth = item.Width,
                Command = item.Command,
                ToolTip = item.ToolTip,
                Content = item.Icon ?? item.Label ?? "...",
            };

            button.SetResourceReference(FrameworkElement.StyleProperty, "CompactInspectorButtonStyle");

            return WrapControlInChip(button, item.ToolTip);
        }

        private static FrameworkElement CreateAutoElement(CompactInspectorPropertyItem item, PropertyInfo property, string toolTip)
        {
            CompactInspectorEditorKind kind = ResolveEditorKind(CompactInspectorEditorKind.Auto, property.PropertyType);
            return kind switch
            {
                CompactInspectorEditorKind.Toggle => CreateToggleElement(item, toolTip),
                CompactInspectorEditorKind.Brush => CreateBrushElement(item, property, toolTip),
                CompactInspectorEditorKind.Enum => CreateEnumElement(item, property, toolTip),
                CompactInspectorEditorKind.Number => CreateTextInputElement(item, toolTip, isNumber: true),
                _ => CreateTextInputElement(item, toolTip, isNumber: false),
            };
        }

        private static CompactInspectorEditorKind ResolveEditorKind(CompactInspectorEditorKind preferredKind, Type propertyType)
        {
            if (preferredKind != CompactInspectorEditorKind.Auto)
            {
                return preferredKind;
            }

            if (propertyType == typeof(bool))
            {
                return CompactInspectorEditorKind.Toggle;
            }

            if (propertyType.IsEnum)
            {
                return CompactInspectorEditorKind.Enum;
            }

            if (propertyType == typeof(double) || propertyType == typeof(float) || propertyType == typeof(int) || propertyType == typeof(long) || propertyType == typeof(decimal))
            {
                return CompactInspectorEditorKind.Number;
            }

            if (propertyType == typeof(Color) || typeof(Brush).IsAssignableFrom(propertyType))
            {
                return CompactInspectorEditorKind.Brush;
            }

            return CompactInspectorEditorKind.Text;
        }

        private static FrameworkElement CreateToggleElement(CompactInspectorPropertyItem item, string toolTip)
        {
            ToggleButton toggleButton = new ToggleButton
            {
                MinWidth = item.ToggleMinWidth,
                Height = Math.Max(item.ToggleHeight, 26),
                Padding = new Thickness(4, 0, 4, 0),
                Margin = new Thickness(0),
                ToolTip = toolTip,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = CreateToggleContent(item, toolTip),
            };

            toggleButton.SetResourceReference(FrameworkElement.StyleProperty, "CompactInspectorToggleButtonStyle");
            toggleButton.SetBinding(ToggleButton.IsCheckedProperty, CreateBinding(item.Source, item.PropertyName));
            return WrapControlInChip(toggleButton, toolTip);
        }

        private static object CreateToggleContent(CompactInspectorPropertyItem item, string toolTip)
        {
            object uncheckedContent = item.Icon ?? item.Label ?? toolTip;
            if (item.CheckedIcon == null)
            {
                return uncheckedContent;
            }

            Grid stateIcon = new Grid
            {
                Width = 18,
                Height = 18,
                IsHitTestVisible = false,
            };
            stateIcon.Children.Add(CreateToggleStatePresenter(uncheckedContent, isCheckedState: false));
            stateIcon.Children.Add(CreateToggleStatePresenter(item.CheckedIcon, isCheckedState: true));
            return stateIcon;
        }

        private static ContentPresenter CreateToggleStatePresenter(object content, bool isCheckedState)
        {
            ContentPresenter presenter = new ContentPresenter
            {
                Content = content,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            Style style = new Style(typeof(ContentPresenter));
            style.Setters.Add(new Setter(UIElement.VisibilityProperty, isCheckedState ? Visibility.Collapsed : Visibility.Visible));

            DataTrigger checkedTrigger = new DataTrigger
            {
                Binding = new Binding(nameof(ToggleButton.IsChecked))
                {
                    RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ToggleButton), 1),
                },
                Value = true,
            };
            checkedTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, isCheckedState ? Visibility.Visible : Visibility.Collapsed));
            style.Triggers.Add(checkedTrigger);
            presenter.Style = style;
            return presenter;
        }

        private static FrameworkElement CreateBrushElement(CompactInspectorPropertyItem item, PropertyInfo property, string toolTip)
        {
            Button button = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                ToolTip = toolTip,
            };

            button.SetResourceReference(FrameworkElement.StyleProperty, "CompactInspectorButtonStyle");

            object? currentValue = property.GetValue(item.Source);
            if (currentValue is Color color)
            {
                button.Background = new SolidColorBrush(color);
            }
            else
            {
                button.SetBinding(Control.BackgroundProperty, new Binding(item.PropertyName)
                {
                    Source = item.Source,
                    Mode = BindingMode.OneWay,
                });
            }

            button.Click += (_, __) => OpenColorPicker(item.Source, property, button);
            Border swatch = WrapControlInChip(button, toolTip);
            swatch.SetResourceReference(Border.BackgroundProperty, "CompactInspectorSwatch");
            swatch.SetResourceReference(Border.BorderBrushProperty, "CV.Border.Workspace");
            swatch.BorderThickness = new Thickness(1);
            swatch.CornerRadius = new CornerRadius(6);
            swatch.Margin = new Thickness(3);
            return swatch;
        }

        private static TextBox CreateTextInputElement(CompactInspectorPropertyItem item, string toolTip, bool isNumber)
        {
            TextBox textBox = new TextBox
            {
                Width = item.Width,
                Margin = new Thickness(0),
                ToolTip = toolTip,
                HorizontalContentAlignment = isNumber ? HorizontalAlignment.Center : HorizontalAlignment.Left,
            };

            textBox.SetResourceReference(FrameworkElement.StyleProperty, "CompactInspectorValueTextBoxStyle");
            AutomationProperties.SetName(textBox, toolTip);
            textBox.SetBinding(TextBox.TextProperty, CreateBinding(item.Source, item.PropertyName));
            if (isNumber)
            {
                // The formatted preview must never write back to the two-way editor.
                textBox.SetBinding(FrameworkElement.TagProperty, new Binding(item.PropertyName) { Source = item.Source, Mode = BindingMode.OneWay });
                TextBlock hint = new TextBlock();
                hint.SetBinding(TextBlock.TextProperty, new Binding(nameof(TextBox.Text)) { Source = textBox, StringFormat = toolTip + "  {0}" });
                textBox.ToolTip = hint;
            }
            return textBox;
        }

        private static FrameworkElement CreateEnumElement(CompactInspectorPropertyItem item, PropertyInfo property, string toolTip)
        {
            ComboBox comboBox = new ComboBox
            {
                Width = Math.Max(item.Width, 72),
                Height = 26,
                MinWidth = Math.Max(item.Width, 72),
                Margin = new Thickness(0),
                ToolTip = toolTip,
                ItemsSource = Enum.GetValues(property.PropertyType),
            };

            comboBox.SetResourceReference(FrameworkElement.StyleProperty, "CompactInspectorValueComboBoxStyle");
            comboBox.SetBinding(Selector.SelectedItemProperty, CreateBinding(item.Source, item.PropertyName));
            return WrapControlInChip(comboBox, toolTip);
        }

        private static FrameworkElement WrapWithLabel(CompactInspectorPropertyItem item, FrameworkElement element, string toolTip)
        {
            FrameworkElement? prefix = CreatePrefixElement(item);
            bool hasLabel = item.ShowLabel && !string.IsNullOrWhiteSpace(item.Label);
            if (element is not TextBox && prefix == null && !hasLabel)
            {
                return element;
            }

            StackPanel stackPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = toolTip,
            };

            if (prefix != null)
            {
                stackPanel.Children.Add(prefix);
            }
            else if (hasLabel)
            {
                TextBlock label = new TextBlock
                {
                    Text = item.Label,
                    Margin = new Thickness(0, 0, 3, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, "CV.Text.WorkspaceMuted");
                stackPanel.Children.Add(label);
            }

            stackPanel.Children.Add(element);
            if (element is not TextBox)
                return stackPanel;

            Border field = new Border { Child = stackPanel, ToolTip = toolTip };
            field.SetResourceReference(FrameworkElement.StyleProperty, "CompactInspectorFieldStyle");
            return field;
        }

        private static FrameworkElement? CreatePrefixElement(CompactInspectorPropertyItem item)
        {
            if (item.EditorKind == CompactInspectorEditorKind.Toggle || item.Icon == null)
            {
                return null;
            }

            FrameworkElement prefix = item.Icon as FrameworkElement
                ?? new TextBlock
                {
                    Text = Convert.ToString(item.Icon, CultureInfo.CurrentCulture) ?? string.Empty,
                };

            prefix.Margin = new Thickness(0, 0, 4, 0);
            prefix.VerticalAlignment = VerticalAlignment.Center;
            if (prefix is TextBlock text && text.ReadLocalValue(TextBlock.ForegroundProperty) == DependencyProperty.UnsetValue)
                text.SetResourceReference(TextBlock.ForegroundProperty, "CV.Text.WorkspaceMuted");
            return prefix;
        }

        private static Border WrapControlInChip(FrameworkElement control, string? toolTip)
        {
            if (!string.IsNullOrWhiteSpace(toolTip))
                AutomationProperties.SetName(control, toolTip);
            Border border = CreateChipBorder(toolTip);
            border.Child = control;
            return border;
        }

        private static Border CreateChipBorder(string? toolTip)
        {
            Border border = new Border
            {
                Margin = new Thickness(2),
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = toolTip,
            };
            border.Background = Brushes.Transparent;
            border.BorderBrush = Brushes.Transparent;
            return border;
        }

        private static Binding CreateBinding(object source, string propertyName)
        {
            return new Binding(propertyName)
            {
                Source = source,
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            };
        }

        private static void OpenColorPicker(object source, PropertyInfo property, Button button)
        {
            HandyControl.Controls.ColorPicker colorPicker = new HandyControl.Controls.ColorPicker();
            object? value = property.GetValue(source);
            if (value is SolidColorBrush solidColorBrush)
            {
                colorPicker.SelectedBrush = solidColorBrush;
            }
            else if (value is Color color)
            {
                colorPicker.SelectedBrush = new SolidColorBrush(color);
            }

            Window window = new Window
            {
                Owner = Application.Current?.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = colorPicker,
                Width = 250,
                Height = 400,
            };
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(window);

            colorPicker.Confirmed += (_, __) =>
            {
                if (property.PropertyType == typeof(Color))
                {
                    property.SetValue(source, colorPicker.SelectedBrush.Color);
                    button.Background = new SolidColorBrush(colorPicker.SelectedBrush.Color);
                }
                else
                {
                    property.SetValue(source, colorPicker.SelectedBrush);
                    button.Background = colorPicker.SelectedBrush;
                }

                window.Close();
            };
            window.Closed += (_, __) => colorPicker.Dispose();
            window.ShowDialog();
        }

        private static string GetDisplayName(object source, PropertyInfo property, string? fallbackLabel)
        {
            ResourceManager? resourceManager = PropertyEditorHelper.GetResourceManager(source);
            string raw = fallbackLabel
                ?? property.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName
                ?? property.Name;

            return resourceManager?.GetString(raw, CultureInfo.CurrentUICulture) ?? raw;
        }
    }
}
