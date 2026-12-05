using ColorVision.Engine.Properties;
using ColorVision.UI;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Services.PhyCameras.Configs;

public sealed class CameraParameterRangeEditor : IPropertyEditor
{
    public DockPanel GenProperties(PropertyInfo property, object obj)
    {
        var row = new DockPanel();
        var label = PropertyEditorHelper.CreateLabel(property, PropertyEditorHelper.GetResourceManager(obj));
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);

        var fields = new Grid { Margin = new Thickness(5, 0, 0, 0), MinWidth = PropertyEditorHelper.ControlMinWidth };
        AddField(nameof(CameraParameterRange.Minimum), EngineLocalization.Get("CameraParameter_Minimum"));
        AddField(nameof(CameraParameterRange.Maximum), EngineLocalization.Get("CameraParameter_Maximum"));
        AddField(nameof(CameraParameterRange.Default), Resources.DefaultValue);
        row.Children.Add(fields);

        return row;

        void AddField(string fieldName, string fieldLabel)
        {
            int column = fields.ColumnDefinitions.Count;
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var field = new DockPanel { Margin = new Thickness(column == 0 ? 0 : 8, 0, 0, 0) };
            var caption = new TextBlock { Text = fieldLabel, VerticalAlignment = VerticalAlignment.Center };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");
            field.Children.Add(caption);

            var binding = PropertyEditorHelper.CreateTwoWayBinding(obj, $"{property.Name}.{fieldName}");
            binding.UpdateSourceTrigger = UpdateSourceTrigger.LostFocus;
            var textBox = PropertyEditorHelper.CreateSmallTextBox(binding);
            textBox.VerticalAlignment = VerticalAlignment.Center;
            textBox.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
            AutomationProperties.SetName(textBox, $"{label.Text} {fieldLabel}");
            field.Children.Add(textBox);
            Grid.SetColumn(field, column);
            fields.Children.Add(field);
        }
    }
}
