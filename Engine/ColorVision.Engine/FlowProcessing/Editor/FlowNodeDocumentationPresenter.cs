using FlowEngineLib;
using FlowEngineLib.Base;
using ST.Library.UI;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using ColorVision.UI.Desktop.Help;

namespace ColorVision.Engine.FlowProcessing.Editor
{
    internal sealed record FlowNodeDocumentation(
        string Title,
        string Summary,
        string Usage,
        string Processing,
        string Notes,
        string TopicId,
        IReadOnlyList<FlowNodePortDocumentation> Inputs,
        IReadOnlyList<FlowNodePortDocumentation> Outputs,
        IReadOnlyList<FlowNodePropertyDocumentation> Properties);

    internal sealed record FlowNodePortDocumentation(string Name);

    internal sealed record FlowNodePropertyDocumentation(string Name, string Description);

    internal static class FlowNodeDocumentationPresenter
    {
        public static FlowNodeDocumentation GetDocumentation(STNode node)
        {
            ArgumentNullException.ThrowIfNull(node);

            Type nodeType = node.GetType();
            FlowNodeDocumentationAttribute? documentationAttribute = nodeType.GetCustomAttribute<FlowNodeDocumentationAttribute>(inherit: true);
            STNodeAttribute? nodeAttribute = nodeType.GetCustomAttribute<STNodeAttribute>(inherit: true);
            string summary = Localize(documentationAttribute?.Summary);
            if (string.IsNullOrWhiteSpace(summary))
                summary = nodeAttribute?.DisplayDescription ?? string.Empty;
            if (string.IsNullOrWhiteSpace(summary))
                summary = GetInspectorText("Flow_NodeInspector_NoDocumentation");

            return new FlowNodeDocumentation(
                string.IsNullOrWhiteSpace(node.Title) ? nodeType.Name : node.Title,
                summary,
                Localize(documentationAttribute?.Usage),
                Localize(documentationAttribute?.Processing),
                Localize(documentationAttribute?.Notes),
                documentationAttribute?.TopicId ?? string.Empty,
                GetPorts(node.GetAllInputOptions()),
                GetPorts(node.GetAllOutputOptions()),
                GetProperties(nodeType));
        }

        public static FrameworkElement Create(STNode node)
        {
            FlowNodeDocumentation documentation = GetDocumentation(node);
            var panel = new StackPanel { Margin = new Thickness(10, 8, 10, 12) };

            var title = new TextBlock
            {
                Text = documentation.Title,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            };
            SetTextBrush(title);
            panel.Children.Add(title);

            if (!string.IsNullOrWhiteSpace(documentation.TopicId))
            {
                var helpButton = new Button
                {
                    Content = GetInspectorText("Flow_NodeInspector_AlgorithmHelp"),
                    ToolTip = GetInspectorText("Flow_NodeInspector_AlgorithmHelpTooltip"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(12, 5, 12, 5),
                    Margin = new Thickness(0, 0, 0, 12)
                };
                helpButton.Click += (_, _) => AlgorithmHelpWindow.ShowTopic(documentation.TopicId, Window.GetWindow(panel));
                panel.Children.Add(helpButton);
            }

            AddSection(panel, GetInspectorText("Flow_NodeInspector_Purpose"), documentation.Summary);
            AddSection(panel, GetInspectorText("Flow_NodeInspector_HowToUse"), documentation.Usage);
            AddSection(panel, GetInspectorText("Flow_NodeInspector_ProcessingOrder"), documentation.Processing);
            AddPortsSection(panel, documentation.Inputs, documentation.Outputs);
            AddPropertiesSection(panel, documentation.Properties);
            AddSection(panel, GetInspectorText("Flow_NodeInspector_Notes"), documentation.Notes);
            return panel;
        }

        private static IReadOnlyList<FlowNodePortDocumentation> GetPorts(IEnumerable<STNodeOption> options)
        {
            return options
                .Where(option => option != null && !ReferenceEquals(option, STNodeOption.Empty)
                    && option.DisplayAnchor == null && !string.IsNullOrWhiteSpace(option.Text))
                .Where(option => option.Text is not ("IN" or "OUT" or "OUT_START")
                    || (!typeof(CVStartCFC).IsAssignableFrom(option.DataType) && !typeof(CVLoopCFC).IsAssignableFrom(option.DataType)))
                .Select(option => new FlowNodePortDocumentation(option.Text))
                .ToArray();
        }

        private static IReadOnlyList<FlowNodePropertyDocumentation> GetProperties(Type nodeType)
        {
            return nodeType.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => FlowNodePropertyMetadataProvider.Instance.IsPropertyManaged(property))
                .Where(property => FlowNodePropertyMetadataProvider.Instance.IsBrowsable(property))
                .Where(property => !FlowNodePropertyMetadataProvider.AdvancedOptions.IsAdvancedProperty(property))
                .Select(property => new FlowNodePropertyDocumentation(
                    FlowNodePropertyMetadataProvider.Instance.GetDisplayName(property) ?? property.Name,
                    FlowNodePropertyMetadataProvider.Instance.GetDescription(property) ?? string.Empty))
                .Where(property => !string.IsNullOrWhiteSpace(property.Description))
                .ToArray();
        }

        private static void AddSection(Panel panel, string heading, string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return;

            panel.Children.Add(CreateHeading(heading));
            var body = new TextBlock
            {
                Text = content,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
                Margin = new Thickness(0, 0, 0, 12)
            };
            SetTextBrush(body);
            panel.Children.Add(body);
        }

        private static void AddPortsSection(
            Panel panel,
            IReadOnlyList<FlowNodePortDocumentation> inputs,
            IReadOnlyList<FlowNodePortDocumentation> outputs)
        {
            if (inputs.Count == 0 && outputs.Count == 0)
                return;

            panel.Children.Add(CreateHeading(GetInspectorText("Flow_NodeInspector_Ports")));
            AddPortRows(panel, GetInspectorText("Flow_NodeInspector_Input"), inputs);
            AddPortRows(panel, GetInspectorText("Flow_NodeInspector_Output"), outputs);
            panel.Children.Add(new Border { Height = 8 });
        }

        private static void AddPortRows(Panel panel, string direction, IReadOnlyList<FlowNodePortDocumentation> ports)
        {
            foreach (FlowNodePortDocumentation port in ports)
            {
                var text = new TextBlock
                {
                    Text = $"{direction} · {port.Name}",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 1, 0, 3)
                };
                SetTextBrush(text);
                panel.Children.Add(text);
            }
        }

        private static void AddPropertiesSection(Panel panel, IReadOnlyList<FlowNodePropertyDocumentation> properties)
        {
            if (properties.Count == 0)
                return;

            panel.Children.Add(CreateHeading(GetInspectorText("Flow_NodeInspector_PropertyDescriptions")));
            foreach (FlowNodePropertyDocumentation property in properties)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
                row.ColumnDefinitions.Add(new ColumnDefinition());

                var name = new TextBlock
                {
                    Text = property.Name,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                SetTextBrush(name);
                row.Children.Add(name);

                var description = new TextBlock
                {
                    Text = property.Description,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19
                };
                SetTextBrush(description);
                Grid.SetColumn(description, 1);
                row.Children.Add(description);
                panel.Children.Add(row);
            }
            panel.Children.Add(new Border { Height = 6 });
        }

        private static TextBlock CreateHeading(string text)
        {
            var heading = new TextBlock
            {
                Text = text,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 2, 0, 5)
            };
            SetTextBrush(heading);
            return heading;
        }

        private static string Localize(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ? string.Empty : Lang.GetOrDefault(value);
        }

        private static string GetInspectorText(string key)
        {
            return Properties.Resources.ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;
        }

        private static void SetTextBrush(TextBlock textBlock)
        {
            textBlock.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");
        }
    }
}
