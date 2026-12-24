using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Tooling;
using System;
using System.Windows;
using System.Windows.Input;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal sealed class AnalysisWorkbenchTool : IEditorTool, IDisposable
{
    private static readonly RoutedCommand OpenAction = new();
    private readonly CommandBinding _openBinding;
    private readonly EditorContext _editor;
    private AnalysisWorkbenchPanel? _panel;
    private AnalysisWorkbenchWindow? _window;

    public AnalysisWorkbenchTool(EditorContext editor)
    {
        _editor = editor;
        Command = new RelayCommand(_ => Open());
        _openBinding = new CommandBinding(OpenAction, (_, args) =>
        {
            if (args.Parameter is not Request request) return;
            args.Handled = true;
            Open();
            _panel?.OpenAction(request.Mode, request.Id, request.Selection, request.ClosePath);
        });
        editor.DrawCanvas.CommandBindings.Add(_openBinding);
    }

    // Route to this image's own workbench, including when the canvas is detached for full screen.
    private sealed record Request(WorkbenchMode Mode, string Id, SelectResult? Selection, bool? ClosePath);

    internal static void Open(ImageProcessingContext image, WorkbenchMode mode, string actionId, SelectResult? selection = null, bool? closePath = null)
    {
        if (image.IsDisposed || !image.ImageShow.HasImage) return;
        if (selection != null && (selection.SourceScope is not { } scope ||
            !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope))) return;
        OpenAction.Execute(new Request(mode, actionId, selection, closePath), image.ImageShow);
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
        _editor.DrawCanvas.CommandBindings.Remove(_openBinding);
        _window?.Close();
        _panel?.Dispose();
        _panel = null;
    }
}
