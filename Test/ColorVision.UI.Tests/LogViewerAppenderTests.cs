using ColorVision.UI.LogImp;
using ColorVision.UI.LogImp.Controls;

namespace ColorVision.UI.Tests;

public sealed class LogViewerAppenderTests
{
    [Fact]
    public void ClosingModuleViewersRestoresTheOriginalRootAppenders()
    {
        WpfTestHost.Invoke(() =>
        {
            var hierarchy = Assert.IsType<log4net.Repository.Hierarchy.Hierarchy>(log4net.LogManager.GetRepository());
            bool configured = hierarchy.Configured;
            var original = hierarchy.Root.Appenders.Cast<log4net.Appender.IAppender>().ToArray();
            try
            {
                using (new ModuleLogViewerBinder(new LogViewerControl(), "WindowsServicePlugin.ServiceManager"))
                {
                    using (new ModuleLogViewerBinder(new LogViewerControl(), "ColorVision.ServiceHost"))
                        Assert.Equal(original.Length + 2, hierarchy.Root.Appenders.Count);
                    Assert.Equal(original.Length + 1, hierarchy.Root.Appenders.Count);
                }
                Assert.Equal(original, hierarchy.Root.Appenders.Cast<log4net.Appender.IAppender>());
            }
            finally
            {
                hierarchy.Configured = configured;
            }
        });
    }
}
