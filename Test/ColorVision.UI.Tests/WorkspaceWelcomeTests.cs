using AvalonDock;
using AvalonDock.Layout;
using ColorVision.Solution.Themes;
using ColorVision.Solution.Workspace;
using ColorVision.UI.Menus.Base.File;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class WorkspaceWelcomeTests
{
    [Fact]
    public Task ClosingLastTabShowsAnInteractiveWelcomePageWithoutADocument() => WpfTestHost.Invoke(async () =>
    {
        var document = new LayoutDocument { Title = "Image", Content = new Border() };
        var pane = new LayoutDocumentPane(document);
        var dock = new DockingManager
        {
            Layout = new LayoutRoot { RootPanel = new LayoutPanel(new LayoutDocumentPaneGroup(pane)) },
            Theme = new AvalonDockTheme(true)
        };
        WorkspaceTabCommands.SetShowNewTabButton(dock, true);
        dock.CommandBindings.Add(MainWindow.CreateNewTabBinding(dock));
        var window = new Window { Content = dock, ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 800, Height = 500 };
        window.CommandBindings.Add(MainWindow.CreateCloseDocumentBinding(dock));
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Null(ViewHelper.FindVisualChild<WorkspaceStartPage>(dock));
            document.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            WorkspaceStartPage Welcome()
            {
                Assert.Empty(pane.Children);
                Assert.False(MenuClose.CloseDocumentCommand.CanExecute(null, window));
                // IsVisible can still be true when AvalonDock has collapsed the pane to zero width.
                var center = new Point(dock.ActualWidth / 2, dock.ActualHeight / 2);
                return Assert.IsType<WorkspaceStartPage>(ViewHelper.HitTestView<WorkspaceStartPage>(dock, center));
            }

            var welcome = Welcome();
            WorkspaceTabCommands.NewTab.Execute(null, dock);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(welcome.IsVisible);
            Assert.Same(Assert.Single(pane.Children).Content, ViewHelper.FindVisualChild<WorkspaceStartPage>(dock));
            MenuClose.CloseDocumentCommand.Execute(null, window);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Welcome();
        }
        finally
        {
            window.Close();
        }
    });
}
