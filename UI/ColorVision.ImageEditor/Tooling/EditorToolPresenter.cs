using ColorVision.ImageEditor.Properties;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Tooling;

/// <summary>Shared presentation for the toolbar and the standalone GenIEditorTool entry point.</summary>
internal readonly record struct EditorToolPresenter(
    string? Label, string? IconTemplateKey, bool StartsGroup, string? ControlStyleKey, ICommand? Command, Binding? TextBinding)
{
    // A format-specific replacement inherits the slot's presentation. Resolve labels in the current culture.
    private sealed record Slot(Func<string> Label, bool StartsGroup = false, bool HasTemplate = true, string? Style = null);
    private static readonly Dictionary<string, Slot> Slots = new(StringComparer.Ordinal)
    {
        ["ImageEditMode"] = new(() => DisplayText.Get("绘图模式")),
        [EditorToolSlots.Magnifier] = new(() => DisplayText.Get("鼠标放大镜")),
        ["ZoomIn"] = new(() => Resources.ZoomIn, StartsGroup: true),
        ["ZoomOut"] = new(() => Resources.ZoomOut),
        ["ZoomUniform"] = new(() => Resources.ZoomUniform),
        ["ZoomRatio"] = new(() => DisplayText.Get("缩放倍率"), HasTemplate: false, Style: "ImageToolbarZoom"),
        ["FullScreen"] = new(() => $"{Resources.FullScreen} (F11)", StartsGroup: true),
        [EditorToolSlots.ReferenceLine] = new(() => Settings.SettingsText.ReferenceLine),
        ["OpenImage"] = new(() => DisplayText.Get("打开图像")),
        ["SaveAs"] = new(() => Resources.SaveAsImage),
        ["CloseImageEditorTool"] = new(() => DisplayText.Get("清空")),
        ["ImageViewSettings"] = new(() => Resources.ImageView_ContextSettings),
        [EditorToolSlots.CieDiagram] = new(() => Resources.Cie_Title, HasTemplate: false),
        ["Histogram"] = new(() => Resources.Histogram_Title),
        ["AnalysisWorkbench"] = new(() => DisplayText.Get("算法分析台")),
        ["View3D"] = new(() => Resources.ThreeD_View3D),
        ["MeasureManager"] = new(() => DisplayText.Get("测量")),
        ["EraseManager"] = new(() => DisplayText.Get("橡皮擦")),
        [EditorToolSlots.Circle] = new(() => Resources.Graphic_CircleShape),
        [EditorToolSlots.Rectangle] = new(() => Resources.Graphic_RectShape),
        ["PolygonManager"] = new(() => DisplayText.Get("多边形")),
        ["ArrowManager"] = new(() => DisplayText.Get("箭头")),
        ["自由套索"] = new(() => DisplayText.Get("自由套索")),
        ["LineManager"] = new(() => DisplayText.Get("线段")),
        ["TextManager"] = new(() => Resources.Draw_Text),
        ["BezierCurveManager"] = new(() => DisplayText.Get("贝塞尔曲线")),
        ["BrushManager"] = new(() => DisplayText.Get("画笔")),
        ["GraphicEditorTool"] = new(() => DisplayText.Get("图形编辑"))
    };

    internal bool Matches(EditorToolPresenter other) =>
        Label == other.Label && IconTemplateKey == other.IconTemplateKey && StartsGroup == other.StartsGroup &&
        ControlStyleKey == other.ControlStyleKey && ReferenceEquals(Command, other.Command) &&
        ReferenceEquals(TextBinding, other.TextBinding);

    internal static EditorToolPresenter Describe(EditorToolEntry entry)
    {
        var descriptor = entry.Descriptor;
        if (entry.Tool is IEditorCustomControlTool)
            return new(null, null, descriptor?.StartsGroup == true, null, null, null);

        Slot? slot = entry.SlotId == null ? null : Slots.GetValueOrDefault(entry.SlotId);
        var text = entry.Tool is IEditorToggleTool ? null : entry.Tool as IEditorTextTool;
        return new(
            descriptor?.Label ?? slot?.Label(),
            descriptor?.IconTemplateKey ?? (slot?.HasTemplate == true ? $"ImageToolbar.Icon.{entry.SlotId}" : null),
            descriptor?.StartsGroup == true || slot?.StartsGroup == true,
            descriptor?.ControlStyleKey ?? slot?.Style,
            text == null ? entry.Tool.Command : null,
            text == null ? null : text.Binding ?? throw new InvalidOperationException("An editor text tool requires a binding."));
    }

    internal static FrameworkElement CreateStandalone(IEditorTool tool)
    {
        var entry = EditorToolEntry.Read(tool);
        var presenter = Describe(entry);
        var element = presenter.Create(tool);
        if (element is ButtonBase && presenter.IconTemplateKey is { } key &&
            key.StartsWith("ImageToolbar.Icon.", StringComparison.Ordinal) && element.TryFindResource(key) == null)
        {
            // The toolbar normally supplies these templates through its local Style.Resources.
            element.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ColorVision.ImageEditor;component/Tooling/ImageToolbarIcons.xaml", UriKind.Relative)
            });
        }
        return element;
    }

    internal FrameworkElement Create(IEditorTool tool)
    {
        if (tool is IEditorCustomControlTool custom) return custom.CreateToolControl();

        FrameworkElement control;
        if (TextBinding != null)
        {
            var field = new TextBox
            {
                BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                DataContext = tool
            };
            if (ControlStyleKey != null) field.SetResourceReference(FrameworkElement.StyleProperty, ControlStyleKey);
            else field.Background = Brushes.Transparent;
            field.SetBinding(TextBox.TextProperty, TextBinding);
            control = field;
        }
        else
        {
            ButtonBase button;
            if (tool is IEditorToggleTool toggle)
            {
                var check = new ToggleButton { DataContext = toggle };
                check.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(IEditorToggleTool.IsChecked))
                {
                    Source = toggle,
                    Mode = BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
                });
                button = check;
            }
            else button = new Button();

            button.Width = button.Height = 28;
            button.Padding = new Thickness(4);
            button.SetResourceReference(FrameworkElement.StyleProperty, ControlStyleKey ?? (button is ToggleButton ? "ImageToolbarToggle" : "CV.Button.ToolbarIcon"));
            button.Command = Command;
            if (IconTemplateKey != null)
            {
                // Do not read or reparent a legacy UIElement when each template creates its own visual.
                button.Content = tool;
                button.SetResourceReference(ContentControl.ContentTemplateProperty, IconTemplateKey);
            }
            else
            {
                object? icon = tool.Icon;
                button.Content = icon is FrameworkElement { Parent: not null } ? Label ?? tool.GuidId : icon;
            }
            control = button;
        }

        if (Label != null)
        {
            control.ToolTip = Label;
            AutomationProperties.SetName(control, Label);
            ToolTipService.SetShowOnDisabled(control, true);
        }
        return control;
    }

    internal static void Release(FrameworkElement control)
    {
        if (control is ButtonBase button)
        {
            if (button is ToggleButton) BindingOperations.ClearBinding(button, ToggleButton.IsCheckedProperty);
            button.Command = null;
            button.Content = null;
        }
        if (control is TextBox) BindingOperations.ClearBinding(control, TextBox.TextProperty);
        control.ClearValue(FrameworkElement.DataContextProperty);
    }
}
