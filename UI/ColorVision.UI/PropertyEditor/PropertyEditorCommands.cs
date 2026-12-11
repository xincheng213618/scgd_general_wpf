using ColorVision.UI.Extension;
using System.ComponentModel;
using System.Reflection;
using System.Resources;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace ColorVision.UI
{
    public static partial class PropertyEditorHelper
    {
        private sealed record CommandPanelOptions(string ExcludedCommand, bool Dense);

        private static readonly DependencyProperty CommandPanelOptionsProperty = DependencyProperty.RegisterAttached(
            "CommandPanelOptions", typeof(CommandPanelOptions), typeof(PropertyEditorHelper),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, OnCommandPanelOptionsChanged));

        private static readonly DependencyProperty GroupedCommandSourceProperty = DependencyProperty.RegisterAttached(
            "GroupedCommandSource", typeof(object), typeof(PropertyEditorHelper));

        public static void ConfigureCommandPanel(DependencyObject host, string excludedCommand, bool dense = false)
            => host.SetValue(CommandPanelOptionsProperty, new CommandPanelOptions(excludedCommand, dense));

        private static void OnCommandPanelOptionsChanged(DependencyObject element, DependencyPropertyChangedEventArgs _)
        {
            // Device info controls generate their commands before being attached to the host.
            if (element is UniformGrid grid && grid.GetValue(GroupedCommandSourceProperty) is { } source)
                BuildCommandPanel(source, grid, compact: false);
        }

        // Keep the existing public signature: device pages and compiled extensions share this entry point.
        public static void GenCommand(object obj, UniformGrid uniformGrid, bool compact = false)
        {
            if (uniformGrid == null) return;
            ArgumentNullException.ThrowIfNull(obj);

            if (compact) uniformGrid.ClearValue(GroupedCommandSourceProperty);
            else uniformGrid.SetValue(GroupedCommandSourceProperty, obj);
            BuildCommandPanel(obj, uniformGrid, compact);
        }

        private static void BuildCommandPanel(object obj, UniformGrid uniformGrid, bool compact)
        {
            uniformGrid.SizeChanged -= CompactCommands_SizeChanged;
            uniformGrid.Children.Clear();
            var options = compact ? null : (CommandPanelOptions?)uniformGrid.GetValue(CommandPanelOptionsProperty);
            bool dense = options?.Dense == true;
            ResourceManager? resources = GetResourceManager(obj);
            var commands = obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
                .Where(property => property.Name != options?.ExcludedCommand)
                .Select(property => (Property: property, Display: property.GetCustomAttribute<CommandDisplayAttribute>(),
                    Category: property.GetCustomAttribute<CategoryAttribute>()?.Category ?? string.Empty))
                .Where(item => item.Display != null && (item.Property.GetCustomAttribute<BrowsableAttribute>()?.Browsable ?? true))
                .Where(item => item.Property.GetValue(obj) is ICommand)
                .OrderBy(item => item.Display!.Order)
                .ToList();

            if (compact)
            {
                uniformGrid.SizeChanged += CompactCommands_SizeChanged;
                foreach (var item in commands)
                    uniformGrid.Children.Add(CreateCommandButton(obj, item.Property, item.Display!, resources, true));
                uniformGrid.AutoUpdateLayout(100);
                return;
            }

            // A single vertical root avoids equal-height category rows imposed by the existing UniformGrid hosts.
            uniformGrid.Columns = 1;
            uniformGrid.Rows = 1;
            if (commands.Count == 0) return;

            var root = new StackPanel();
            root.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ColorVision.UI;component/PropertyEditor/CommandPanelStyles.xaml", UriKind.Relative)
            });
            uniformGrid.Children.Add(root);
            var groups = commands.GroupBy(item => item.Category)
                .OrderBy(group => group.Min(item => item.Display!.CategoryOrder))
                .ThenBy(group => group.Min(item => item.Display!.Order))
                .ToList();

            foreach (var group in groups)
            {
                var content = new StackPanel();
                if (!string.IsNullOrWhiteSpace(group.Key) || groups.Count > 1)
                {
                    var heading = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(group.Key) ? Properties.Resources.CommandOtherActions : GetLocalizedString(resources, group.Key)
                    };
                    heading.SetResourceReference(FrameworkElement.StyleProperty, dense ? "PropertyEditorCommandHeading.Dense" : "PropertyEditorCommandHeading");
                    content.Children.Add(heading);
                }

                var buttons = new Grid();
                double twoColumnWidth = dense ? 340 : 460;
                buttons.SizeChanged += (_, e) => ArrangeCategory(buttons, e.NewSize.Width < twoColumnWidth ? 1 : 2);
                foreach (var item in group)
                    buttons.Children.Add(CreateCommandButton(obj, item.Property, item.Display!, resources, false, dense));
                ArrangeCategory(buttons, 2);
                foreach (Button button in buttons.Children)
                    button.IsVisibleChanged += (_, _) => ArrangeCategory(buttons, buttons.ActualWidth < twoColumnWidth ? 1 : 2);
                content.Children.Add(buttons);

                var section = new Border { Child = content };
                section.SetResourceReference(FrameworkElement.StyleProperty, dense ? "PropertyEditorCommandSection.Dense" : "PropertyEditorCommandSection");
                root.Children.Add(section);
            }
        }

        private static Button CreateCommandButton(object source, PropertyInfo property, CommandDisplayAttribute display, ResourceManager? resources, bool compact, bool dense = false)
        {
            string name = GetDisplayName(resources, property, display.DisplayName);
            string description = GetDescription(resources, property);
            var button = new Button
            {
                Tag = property,
                ToolTip = string.IsNullOrWhiteSpace(description) ? name : $"{name}\n{description}",
                HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch
            };
            button.SetBinding(Button.CommandProperty, new Binding(property.Name) { Source = source, Mode = BindingMode.OneWay });
            AutomationProperties.SetName(button, name);
            AutomationProperties.SetHelpText(button, description);
            ApplyVisibilityBinding(button, property, source);

            if (compact)
            {
                button.Margin = new Thickness(2, 0, 2, 0);
                button.Content = name;
                button.SetResourceReference(FrameworkElement.StyleProperty, "ButtonDefault.Small");
            }
            else
            {
                button.SetResourceReference(FrameworkElement.StyleProperty, dense ? "PropertyEditorCommandButton.Dense" : "PropertyEditorCommandButton");
                var text = new StackPanel();
                var title = new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeights.Normal, TextWrapping = TextWrapping.Wrap };
                title.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Button.Foreground))
                {
                    RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
                });
                text.Children.Add(title);
                button.Content = text;
            }

            if (display.CommandType == CommandType.Highlighted)
                button.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
            return button;
        }

        private static void CompactCommands_SizeChanged(object sender, SizeChangedEventArgs e) => ((UniformGrid)sender).AutoUpdateLayout(100);
        private static void ArrangeCategory(Grid grid, int columns)
        {
            var buttons = grid.Children.OfType<Button>().Where(button => button.Visibility != Visibility.Collapsed).ToList();
            columns = Math.Min(columns, Math.Max(1, buttons.Count));
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (int column = 0; column < columns; column++)
                grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int row = 0; row < (buttons.Count + columns - 1) / columns; row++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int index = 0; index < buttons.Count; index++)
            {
                Grid.SetRow(buttons[index], index / columns);
                Grid.SetColumn(buttons[index], index % columns);
                Grid.SetColumnSpan(buttons[index], index == buttons.Count - 1 ? columns - index % columns : 1);
            }
        }
    }
}
