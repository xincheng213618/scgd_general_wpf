using ColorVision.ImageEditor.Properties;
using log4net;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Tooling
{
    /// <summary>Owns toolbar attachments and generated controls, while tool instances remain owned by the extension host.</summary>
    internal sealed class EditorToolbarComposer
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(EditorToolbarComposer));
        private readonly Func<ToolBarLocal, ToolBar?> _resolveToolbar;
        private readonly Binding _enabledWithImage;
        private readonly Binding _visibleWithImage;
        private readonly List<FrameworkElement> _generatedToolElements = new();
        private readonly HashSet<ButtonBase> _generatedIconHosts = new();

        internal EditorToolbarComposer(Func<ToolBarLocal, ToolBar?> resolveToolbar, DrawCanvas canvas)
        {
            ArgumentNullException.ThrowIfNull(resolveToolbar);
            _resolveToolbar = resolveToolbar;
            _enabledWithImage = new Binding(nameof(DrawCanvas.HasImage)) { Source = canvas };
            _visibleWithImage = new Binding(nameof(DrawCanvas.HasImage)) { Source = canvas, Converter = new BooleanToVisibilityConverter() };
        }

        internal void Refresh(IEnumerable<IEditorTool> tools)
        {
            Clear();

            List<(IEditorTool Tool, ToolBarLocal Location, int Order)> entries = [];
            foreach (IEditorTool tool in tools)
            {
                try { entries.Add((tool, tool.ToolBarLocal, tool.Order)); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Warn($"Skip toolbar placement from {tool.GetType().FullName}.", ex);
                }
            }

            foreach (var group in entries.GroupBy(entry => entry.Location))
            {
                ToolBar? toolBar = _resolveToolbar(group.Key);
                if (toolBar == null) continue;
                Thickness margin = GetSpacingFor(group.Key);
                foreach (var entry in group.OrderBy(entry => entry.Order))
                {
                    var tool = entry.Tool;
                    FrameworkElement? button = null;
                    try
                    {
                        var behavior = tool.EmptyViewBehavior;
                        var control = CreateToolControl(tool);
                        if (control == null || control.Parent != null)
                        {
                            Log.Warn($"Skip missing or already attached toolbar control from {tool.GetType().FullName}.");
                            continue;
                        }
                        button = control;
                        string? id = null;
                        if (tool is not IEditorCustomControlTool)
                        {
                            id = tool.GuidId;
                            ConfigureTool(button, id);
                        }
                        if (behavior != EmptyViewBehavior.Enabled)
                            button.SetBinding(UIElement.IsEnabledProperty, _enabledWithImage);
                        if (behavior == EmptyViewBehavior.Hidden)
                        {
                            button.SetBinding(UIElement.VisibilityProperty, _visibleWithImage);
                            button.Loaded += RemeasureVisibleItem;
                        }
                        if (toolBar.Items.Count > 0 && group.Key == ToolBarLocal.Top && id is ("ZoomIn" or "FullScreen"))
                        {
                            var separator = new Separator();
                            separator.SetResourceReference(FrameworkElement.StyleProperty, "ImageToolbarSeparator");
                            AddItem(toolBar, separator);
                        }
                        else if (toolBar.Items.Count > 0) button.Margin = margin;
                        AddItem(toolBar, button);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        if (button != null) Detach(button);
                        Log.Warn($"Skip toolbar control from {tool.GetType().FullName}.", ex);
                    }
                }
            }
        }

        private void AddItem(ToolBar toolbar, FrameworkElement item)
        {
            toolbar.Items.Add(item);
            _generatedToolElements.Add(item);
        }

        private void ConfigureTool(FrameworkElement control, string? id)
        {
            if (control is ButtonBase host)
            {
                _generatedIconHosts.Add(host);
                host.SetResourceReference(FrameworkElement.StyleProperty, host is ToggleButton ? "ImageToolbarToggle" : "CV.Button.ToolbarIcon");
            }
            else if (control is TextBox && id == "ZoomRatio")
            {
                control.ClearValue(Control.BackgroundProperty);
                control.SetResourceReference(FrameworkElement.StyleProperty, "ImageToolbarZoom");
            }

            // Format-specific tools can replace a built-in slot (e.g. the CVCIE magnifier).
            string? label = id switch
            {
                "ImageEditMode" => DisplayText.Get("绘图模式"),
                "MouseMagnifierManager" => DisplayText.Get("鼠标放大镜"),
                "ZoomIn" => Resources.ZoomIn,
                "ZoomOut" => Resources.ZoomOut,
                "ZoomUniform" => Resources.ZoomUniform,
                "ZoomRatio" => DisplayText.Get("缩放倍率"),
                "FullScreen" => $"{Resources.FullScreen} (F11)",
                "ToolReferenceLine" => Settings.SettingsText.ReferenceLine,
                "OpenImage" => DisplayText.Get("打开图像"),
                "SaveAs" => Resources.SaveAsImage,
                "CloseImageEditorTool" => DisplayText.Get("清空"),
                "ImageViewSettings" => Resources.ImageView_ContextSettings,
                "CIE1931" => Resources.Cie_Title,
                "Histogram" => Resources.Histogram_Title,
                "AnalysisWorkbench" => DisplayText.Get("算法分析台"),
                "View3D" => Resources.ThreeD_View3D,
                "MeasureManager" => DisplayText.Get("测量"),
                "EraseManager" => DisplayText.Get("橡皮擦"),
                "CircleManager" => Resources.Graphic_CircleShape,
                "RectangleManager" => Resources.Graphic_RectShape,
                "PolygonManager" => DisplayText.Get("多边形"),
                "ArrowManager" => DisplayText.Get("箭头"),
                "自由套索" => DisplayText.Get("自由套索"),
                "LineManager" => DisplayText.Get("线段"),
                "TextManager" => Resources.Draw_Text,
                "BezierCurveManager" => DisplayText.Get("贝塞尔曲线"),
                "BrushManager" => DisplayText.Get("画笔"),
                "GraphicEditorTool" => DisplayText.Get("图形编辑"),
                _ => null
            };
            if (label == null) return;
            if (control is ButtonBase button && id != "CIE1931")
                button.SetResourceReference(ContentControl.ContentTemplateProperty, $"ImageToolbar.Icon.{id}");
            control.ToolTip = label;
            AutomationProperties.SetName(control, label);
            ToolTipService.SetShowOnDisabled(control, true);
        }

        private static void RemeasureVisibleItem(object sender, RoutedEventArgs e)
        {
            // A reused, collapsed item can become visible while detached during the first camera frame.
            // WPF may then cache a zero-length toolbar slot until its panel measures the item again.
            if (sender is FrameworkElement { Visibility: Visibility.Visible } item &&
                !ToolBar.GetIsOverflowItem(item) && VisualTreeHelper.GetParent(item) is ToolBarPanel panel &&
                (panel.Orientation == Orientation.Vertical ? item.DesiredSize.Height : item.DesiredSize.Width) == 0)
                panel.InvalidateMeasure();
        }

        internal void Clear()
        {
            foreach (FrameworkElement element in _generatedToolElements) Detach(element);
            _generatedToolElements.Clear();
            _generatedIconHosts.Clear();
        }

        private void Detach(FrameworkElement element)
        {
            try
            {
                element.Loaded -= RemeasureVisibleItem;
                if (BindingOperations.GetBinding(element, UIElement.IsEnabledProperty) == _enabledWithImage)
                    BindingOperations.ClearBinding(element, UIElement.IsEnabledProperty);
                if (BindingOperations.GetBinding(element, UIElement.VisibilityProperty) == _visibleWithImage)
                    BindingOperations.ClearBinding(element, UIElement.VisibilityProperty);
                if (element is ButtonBase buttonBase && _generatedIconHosts.Remove(buttonBase))
                {
                    buttonBase.Content = null;
                }

                if (element.Parent is ToolBar parentToolBar)
                {
                    parentToolBar.Items.Remove(element);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn($"Failed to detach toolbar control {element.GetType().FullName}.", ex);
            }
        }

        internal static FrameworkElement CreateToolControl(IEditorTool editorTool)
        {
            if (editorTool is IEditorCustomControlTool customControlTool)
            {
                return customControlTool.CreateToolControl();
            }
            else if (editorTool is IEditorToggleTool toggleTool)
            {
                var tbtn = new ToggleButton
                {
                    Height = 28,
                    Width = 28,
                    Padding = new Thickness(4),
                    Command = editorTool.Command,
                    DataContext = toggleTool
                };

                // Bind IsChecked to the tool's IsChecked property (two-way)
                var binding = new Binding(nameof(IEditorToggleTool.IsChecked))
                {
                    Source = toggleTool,
                    Mode = BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
                };
                tbtn.SetBinding(ToggleButton.IsCheckedProperty, binding);
                tbtn.Content = editorTool.Icon;
                return tbtn;
            }
            else if (editorTool is IEditorTextTool editorTextTool)
            {
                TextBox textBox = new TextBox()
                {
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(1),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    DataContext = editorTextTool
                };
                textBox.SetBinding(TextBox.TextProperty, editorTextTool.Binding);
                return textBox;
            }
            else
            {
                var button = new Button() { Height = 28, Width = 28, Padding = new Thickness(4) };
                button.Command = editorTool.Command;
                button.Content = editorTool.Icon;
                return button;
            }
        }

        private static Thickness GetSpacingFor(ToolBarLocal loc)
        {
            return loc is ToolBarLocal.Left or ToolBarLocal.Right or ToolBarLocal.LeftTop or ToolBarLocal.RightBottom
                ? new Thickness(0, 2, 0, 0)
                : new Thickness(2, 0, 0, 0);
        }

        internal static Image CreateResourceImage(string resourcePath)
        {
            var image = new Image();
            // 动态资源引用，资源变更时自动更新
            image.SetResourceReference(Image.SourceProperty, resourcePath);
            return image;
        }
    }
}
