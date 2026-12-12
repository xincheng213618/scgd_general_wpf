using ColorVision.Common.MVVM;
using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal sealed class AnalysisWorkbenchTool : IEditorCustomControlTool, IDisposable
{
    private readonly EditorContext _editor;
    private AnalysisWorkbenchPanel? _panel;
    private AnalysisWorkbenchWindow? _window;

    public AnalysisWorkbenchTool(EditorContext editor)
    {
        _editor = editor;
        Command = new RelayCommand(_ => Open());
    }

    public ToolBarLocal ToolBarLocal => ToolBarLocal.Right;
    public EmptyViewBehavior EmptyViewBehavior => EmptyViewBehavior.Hidden;
    public string GuidId => "AnalysisWorkbench";
    public int Order => 20;
    public object? Icon => null;
    public ICommand Command { get; }

    public FrameworkElement CreateToolControl()
    {
        var icon = new Path
        {
            Width = 17, Height = 17, Stretch = Stretch.Uniform, StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Data = Geometry.Parse("M1,6 V1 H6 M14,1 H19 V6 M19,14 V19 H14 M6,19 H1 V14 M1,11 H5 L8,5 L12,15 L15,9 H19")
        };
        icon.SetResourceReference(Shape.StrokeProperty, "GlobalTextBrush");
        var button = new Button { Content = icon, Command = Command, Width = 27, Height = 27, Padding = new Thickness(3), ToolTip = DisplayText.Get("算法分析台") };
        AutomationProperties.SetName(button, (string)button.ToolTip);
        return button;
    }

    private void Open()
    {
        if (_editor.ProcessingContext.IsDisposed || !_editor.DrawCanvas.HasImage) return;
        if (_window != null)
        {
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
            return;
        }

        if (_panel == null)
            _panel = new AnalysisWorkbenchPanel(_editor, new());
        else
            _panel.Refresh();
        _window = new AnalysisWorkbenchWindow(_editor.ImageView.ImageContentGrid, _panel);
        _window.Closed += (_, _) => _window = null;
        _window.Show();
    }

    public void Dispose()
    {
        _window?.Close();
        _panel?.Dispose();
        _panel = null;
    }
}
