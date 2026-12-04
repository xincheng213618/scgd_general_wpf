using AvalonDock.Layout;
using System.Windows;
using System.Windows.Input;

namespace ColorVision.Solution.Workspace;

public static class WorkspaceTabCommands
{
    private const string TabContentIdPrefix = "WorkspaceTab:";

    public static readonly DependencyProperty ShowNewTabButtonProperty = DependencyProperty.RegisterAttached(
        "ShowNewTabButton", typeof(bool), typeof(WorkspaceTabCommands), new PropertyMetadata(false));

    public static bool GetShowNewTabButton(DependencyObject element) => (bool)element.GetValue(ShowNewTabButtonProperty);

    public static void SetShowNewTabButton(DependencyObject element, bool value) => element.SetValue(ShowNewTabButtonProperty, value);

    public static string NewTabTitle => DisplayText.Get("新建标签页");

    public static RoutedUICommand NewTab { get; } = new(NewTabTitle, nameof(NewTab), typeof(WorkspaceTabCommands));

    public static LayoutDocument CreateBlankTab(LayoutRoot layout, LayoutDocumentPane? requestedPane = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        LayoutDocumentPane pane = requestedPane is { Root: var requestedRoot } && ReferenceEquals(requestedRoot, layout)
            ? requestedPane
            : (layout.ActiveContent as LayoutDocument)?.Parent as LayoutDocumentPane
                ?? DockLayoutManager.GetOrCreateDocumentPane(layout);

        var page = new WorkspaceStartPage();
        var document = new LayoutDocument
        {
            ContentId = TabContentIdPrefix + Guid.NewGuid().ToString("N"),
            Title = page.PageTitle,
            Content = page,
            CanClose = true,
        };

        // Docking and layout reset can unload and reparent a live tab. Its content
        // belongs to the document until the tab or its owning shell closes.
        Window? owner = layout.Manager is { } manager ? Window.GetWindow(manager) : null;
        page.PageTitleChanged += UpdateTitle;
        document.Closed += ReleaseContent;
        if (owner != null) owner.Closed += ReleaseContent;

        pane.Children.Add(document);
        pane.SelectedContentIndex = pane.IndexOf(document);
        document.IsActive = true;
        return document;

        void UpdateTitle(object? sender, EventArgs args) => document.Title = page.PageTitle;

        void ReleaseContent(object? sender, EventArgs args)
        {
            page.PageTitleChanged -= UpdateTitle;
            document.Closed -= ReleaseContent;
            if (owner != null) owner.Closed -= ReleaseContent;
            document.Content = null;
            page.Dispose();
        }
    }

    internal static bool IsWorkspaceTab(LayoutDocument document)
        => document.ContentId?.StartsWith(TabContentIdPrefix, StringComparison.Ordinal) == true;
}
