using ColorVision.UI;
using FlowEngineLib;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ColorVision.Engine.PropertyEditor;

public sealed class CamMotorCommandPropertiesEditor : IPropertyEditor
{
    public DockPanel GenProperties(PropertyInfo property, object obj)
    {
        var panel = new DockPanel();
        panel.Children.Add(PropertyEditorHelper.CreateLabel(property, PropertyEditorHelper.GetResourceManager(obj)));
        var commands = new ComboBox
        {
            Margin = new Thickness(5, 0, 0, 0),
            MinWidth = PropertyEditorHelper.ControlMinWidth,
            Style = PropertyEditorHelper.ComboBoxSmallStyle,
            ItemsSource = Enum.GetValues<CamMotorRunType>()
                .Select(command => KeyValuePair.Create(command, CamMotorNode.GetCommandLabel(command))).ToArray(),
            SelectedValuePath = "Key",
            DisplayMemberPath = "Value"
        };
        commands.SetBinding(Selector.SelectedValueProperty, PropertyEditorHelper.CreateTwoWayBinding(obj, property));
        panel.Children.Add(commands);
        return panel;
    }
}
