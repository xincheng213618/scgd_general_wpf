using ColorVision.UI;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.PhyCameras.Configs
{
    public sealed class OpticalCenterPropertiesEditor : IPropertyEditor
    {
        public DockPanel GenProperties(PropertyInfo property, object obj)
        {
            var row = new DockPanel();
            var label = PropertyEditorHelper.CreateLabel(property, PropertyEditorHelper.GetResourceManager(obj));
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);

            var coordinates = new Grid { Margin = new Thickness(5, 0, 0, 0), MinWidth = PropertyEditorHelper.ControlMinWidth };
            coordinates.ColumnDefinitions.Add(new ColumnDefinition());
            coordinates.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            coordinates.ColumnDefinitions.Add(new ColumnDefinition());
            coordinates.Children.Add(CreateCoordinate(obj, nameof(PhyCameraCfg.OpticalCenterX), label.Text, "X"));
            var y = CreateCoordinate(obj, nameof(PhyCameraCfg.OpticalCenterY), label.Text, "Y");
            Grid.SetColumn(y, 2);
            coordinates.Children.Add(y);
            row.Children.Add(coordinates);
            return row;
        }

        private static DockPanel CreateCoordinate(object obj, string path, string label, string axis)
        {
            var field = new DockPanel();
            field.Children.Add(new TextBlock { Text = axis, VerticalAlignment = VerticalAlignment.Center });

            var binding = PropertyEditorHelper.CreateTwoWayBinding(obj, path);
            binding.TargetNullValue = string.Empty;
            binding.StringFormat = "0.0################";
            var textBox = PropertyEditorHelper.CreateSmallTextBox(binding);
            AutomationProperties.SetName(textBox, $"{label} {axis}");
            textBox.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
            field.Children.Add(textBox);
            return field;
        }
    }
}
