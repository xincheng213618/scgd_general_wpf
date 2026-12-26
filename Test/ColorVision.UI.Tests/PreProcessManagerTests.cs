using ColorVision.Engine.FlowProcessing.PreProcess;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class PreProcessManagerTests
{
    [Fact]
    public void FreshConfigurationPersistsOneEnabledCacheCleanup()
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            var manager = config.Load();
            var action = Assert.Single(manager.Processes);
            var cleanup = Assert.IsType<FolderSizePreProcessor>(action.Process);

            Assert.True(action.IsEnabled);
            Assert.Same(action, manager.SelectedProcess);
            Assert.Equal(100L * 1024 * 1024 * 1024, cleanup.Config.TriggerSizeBytes);
            Assert.Equal(50L * 1024 * 1024 * 1024, cleanup.Config.TargetSizeBytes);

            var restored = config.Load();
            Assert.True(Assert.Single(restored.Processes).IsEnabled);
            Assert.IsType<FolderSizePreProcessor>(Assert.Single(restored.GetEnabledProcesses("Any flow")));
        });
    }

    private sealed class IsolatedConfig : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ColorVision_PreProcess_{Guid.NewGuid():N}", "PreProcessConfig.json");

        public PreProcessManager Load()
        {
            AssemblyHandler.GetInstance().RegisterAssembly(typeof(PreProcessManager).Assembly);
            return new PreProcessManager(Path);
        }

        public void Dispose()
        {
            if (File.Exists(Path)) File.Delete(Path);
            string directory = System.IO.Path.GetDirectoryName(Path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }
}
