using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.UI;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.PropertyEditor;

public sealed class LocalAutoFocusPropertiesEditor : IPropertyEditor
{
    public DockPanel GenProperties(PropertyInfo property, object obj)
    {
        var node = (ILocalFocusNode)obj;
        var panel = new DockPanel();
        panel.Children.Add(PropertyEditorHelper.CreateLabel(property, PropertyEditorHelper.GetResourceManager(obj)));
        var edit = new Button
        {
            Content = EngineLocalization.Get("编辑…"), Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(8, 0, 0, 0)
        };
        DockPanel.SetDock(edit, Dock.Right);
        panel.Children.Add(edit);
        var summary = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        summary.SetBinding(TextBlock.TextProperty, new Binding(property.Name) { Source = node, Converter = new SummaryConverter(node) });
        summary.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = summary });
        panel.Children.Add(summary);
        edit.Click += (_, _) =>
        {
            var device = LocalFlowFocus.FindCamera(node.DeviceCode);
            var display = device?.DisplayConfig ?? new DisplayCameraConfig { AutoFocusTemplateIndex = -1 };
            var motor = device?.PhyCamera?.Config.MotorConfig ?? device?.Config.MotorConfig ?? new MotorConfig();
            var editor = new LocalAutoFocusConfigurationWindow(display, motor, nodeJson: node.AutoFocusJson, legacyName: node.LegacyFocusName,
                cameraId: device?.LocalCameraSession.OpenedCameraId ?? device?.Config.CameraID)
                { Owner = Window.GetWindow(panel) };
            if (editor.ShowDialog() != true) return;
            node.LegacyFocusName = null;
            node.AutoFocusJson = editor.NodeJson!;
        };
        return panel;
    }

    private sealed class SummaryConverter(ILocalFocusNode node) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string { Length: > 0 } json)
                return string.IsNullOrWhiteSpace(node.LegacyFocusName) ? EngineLocalization.Get("跟随设备") : node.LegacyFocusName;
            try
            {
                var focus = LocalAutoFocusParameters.FromJson(json);
                return $"{focus.Minimum} – {focus.Maximum} · {focus.Evaluation}";
            }
            catch (InvalidOperationException) { return EngineLocalization.Get("配置有误"); }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
