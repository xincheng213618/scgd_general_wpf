using ColorVision.UI.LogImp;
using ColorVision.UI.LogImp.Controls;
using log4net.Core;
using log4net.Layout;
using System.Collections.Specialized;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class LogViewerAppenderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlushKeepsLogsAddedDuringPublication(bool closeDuringFlush)
    {
        Task drained = WpfTestHost.Invoke(() =>
        {
            var viewer = new LogViewerControl { ViewerMode = LogViewerMode.Virtualized };
            viewer.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var config = new LogViewConfig { AutoRefresh = true, AutoScrollToEnd = false, LogFlushIntervalMs = 60_000, MaxEntries = 10 };
            var appender = new LogViewerAppender(viewer, config) { Layout = new PatternLayout("%message") };
            bool added = false;
            ((INotifyCollectionChanged)viewer.VisibleEntries).CollectionChanged += (_, _) =>
            {
                if (added) return;
                added = true;
                appender.DoAppend(Event("second"));
                if (closeDuringFlush) appender.Close();
            };

            appender.DoAppend(Event("first"));
            typeof(LogViewerAppender).GetMethod("QueueFlush", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(appender, [false]);

            return viewer.Dispatcher.InvokeAsync(() =>
            {
                using (appender)
                    Assert.Equal(new[] { "first", "second" }, viewer.VisibleEntries.Select(entry => entry.Text));
            }, DispatcherPriority.ApplicationIdle).Task;
        });

        await drained.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static LoggingEvent Event(string message) => new(new LoggingEventData { Level = Level.Info, Message = message });
}
