using ColorVision.Common.MVVM;
using System;
using System.Windows;
using System.Windows.Input;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal sealed class AnalysisWorkbenchTool : IEditorTool, IDisposable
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
