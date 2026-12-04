using AvalonDock;
using ColorVision.Solution.Workspace;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Themes;

/// <summary>Places the new-tab action after the tabs, at the right edge when they overflow.</summary>
public sealed class DocumentTabStripPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var tabs = (StableDocumentPaneTabPanel)InternalChildren[0];
        var addButton = InternalChildren[1];
        addButton.Measure(availableSize);
        tabs.Measure(new Size(Math.Max(0, availableSize.Width - addButton.DesiredSize.Width), availableSize.Height));

        return new Size(tabs.DesiredSize.Width + addButton.DesiredSize.Width,
            Math.Max(tabs.DesiredSize.Height, addButton.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var tabs = (StableDocumentPaneTabPanel)InternalChildren[0];
        var addButton = InternalChildren[1];
        double addButtonWidth = Math.Min(addButton.DesiredSize.Width, finalSize.Width);
        double tabsWidth = finalSize.Width - addButtonWidth;
        // The desired width is capped at the available space during measure. An
        // overflowing tab strip can change its visible subset without moving this button.
        double addButtonLeft = Math.Min(tabs.DesiredSize.Width, tabsWidth);
        tabs.Arrange(new Rect(0, 0, tabsWidth, finalSize.Height));
        addButton.Arrange(new Rect(addButtonLeft, 0, addButtonWidth, finalSize.Height));

        return finalSize;
    }
}

public sealed class WorkspaceNewTabButtonEnabledConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is DockingManager manager && WorkspaceTabCommands.GetShowNewTabButton(manager);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
