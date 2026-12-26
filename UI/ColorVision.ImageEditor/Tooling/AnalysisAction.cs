using System;
using System.Linq;
using System.Windows.Input;

namespace ColorVision.ImageEditor.Tooling;

public enum WorkbenchMode
{
    Analysis,
    Processing,
    Service
}

/// <summary>An executable leaf from one of the current image's algorithm menus.</summary>
internal sealed class AnalysisAction(string id, string title, string group, ICommand command, EditorContext context, IIEditorToolContextMenu? provider)
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Group { get; } = group;
    public IIEditorToolContextMenu? Provider { get; } = provider;

    private readonly string _searchText = Compact($"{title}|{group}|{id}");

    public bool Matches(string query) => string.IsNullOrWhiteSpace(query)
        || _searchText.Contains(Compact(query), StringComparison.OrdinalIgnoreCase);

    private static string Compact(string text) => new(text.Where(c => !char.IsWhiteSpace(c) && c != '·').ToArray());

    public bool CanExecute() => !context.ProcessingContext.IsDisposed && context.DrawCanvas.HasImage && !context.ImageView.IsDisplayingPreviousImage
        && ImageContextMenuComposer.CanExecute(command, context.ImageView);

    public void Execute()
    {
        if (!CanExecute()) return;
        if (command is RoutedCommand routed)
            routed.Execute(null, context.ImageView);
        else
            command.Execute(null);
    }
}
