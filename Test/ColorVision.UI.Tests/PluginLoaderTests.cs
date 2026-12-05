using ColorVision.Recovery;
using ColorVision.UI.Plugins;
using System.IO;

namespace ColorVision.UI.Tests
{
    [Collection(AssemblyDiscoveryCollection.CollectionName)]
    public sealed class PluginLoaderTests
    {
        [Fact]
        public void SkipOnceMatchingIsCaseInsensitive()
        {
            Assert.True(PluginLoader.ShouldSkipPlugin(["sPeCtRuM"], "SPECTRUM", "DifferentDirectory"));
        }

        [Fact]
        public void ManifestPluginCanBeSkippedByManifestId()
        {
            Assert.True(PluginLoader.ShouldSkipPlugin(["camera.plugin"], "camera.plugin", "CameraDirectory"));
        }

        [Fact]
        public void ManifestPluginCanBeSkippedByDirectoryName()
        {
            Assert.True(PluginLoader.ShouldSkipPlugin(["CameraDirectory"], "camera.plugin", "CameraDirectory"));
        }

        [Fact]
        public void LegacyPluginCanBeSkippedByDirectoryName()
        {
            Assert.True(PluginLoader.ShouldSkipPlugin(["LegacyCamera"], null, "LegacyCamera"));
        }

        [Fact]
        public void EmptySkipOnceCollectionDoesNotSkipPlugin()
        {
            Assert.False(PluginLoader.ShouldSkipPlugin([], "camera.plugin", "CameraDirectory"));
        }

        [Theory]
        [InlineData("camera.plugin", false)]
        [InlineData("CAMERADIRECTORY", false)]
        [InlineData("camera.plugin", true)]
        public async Task PersistedDisableMatchesRecoveryAndCanBeReenabled(string savedKey, bool hasStaleEnabledEntry)
        {
            string root = Path.Combine(Path.GetTempPath(), $"ColorVisionPluginLoaderTests-{Guid.NewGuid():N}");
            string plugins = Path.Combine(root, "Plugins");
            string directory = Directory.CreateDirectory(Path.Combine(plugins, "CameraDirectory")).FullName;
            string configPath = Path.Combine(root, "plugins.json");
            try
            {
                File.WriteAllText(Path.Combine(directory, "manifest.json"), """{"id":"Camera.Plugin","dllpath":"Missing.dll"}""");
                string staleEntry = hasStaleEnabledEntry ? """, "Camera.Plugin":{"Enabled":true}""" : string.Empty;
                File.WriteAllText(configPath, $$$"""{"Plugins":{"{{{savedKey}}}":{"Enabled":false}{{{staleEntry}}}}}""");
                PluginLoaderConfig config = PluginLoaderConfig.Load(configPath);
                Assert.False(Assert.Single(StartupRecoveryPluginScanner.Scan(plugins, null, config)).IsEnabled);

                var started = new List<string>();
                var report = await PluginLoader.LoadPluginsCoreAsync(plugins, null, null, started.Add, config, null);

                Assert.Equal(PluginLoadStatus.Disabled, Assert.Single(report.Results).Status);
                Assert.Empty(started);

                config = PluginLoaderConfig.Load(configPath);
                var entry = Assert.Single(config.Plugins);
                Assert.Equal("Camera.Plugin", entry.Key);
                Assert.False(entry.Value.Enabled);
                entry.Value.Enabled = true; // Marketplace toggles this same instance.
                config.Save();

                config = PluginLoaderConfig.Load(configPath);
                Assert.True(Assert.Single(StartupRecoveryPluginScanner.Scan(plugins, null, config)).IsEnabled);
                report = await PluginLoader.LoadPluginsCoreAsync(plugins, null, null, started.Add, config, null);

                Assert.Equal("Camera.Plugin", Assert.Single(started));
                var attempt = Assert.Single(report.Results);
                Assert.Equal(PluginLoadStatus.Failed, attempt.Status);
                Assert.Contains("Missing.dll", attempt.Detail);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DirectoryAliasDoesNotConsumeAnInstalledManifestKey(bool hasManifest)
        {
            string root = Path.Combine(Path.GetTempPath(), $"ColorVisionPluginLoaderTests-{Guid.NewGuid():N}");
            string plugins = Path.Combine(root, "Plugins");
            string alias = Directory.CreateDirectory(Path.Combine(plugins, "Camera.Plugin")).FullName;
            string owner = Directory.CreateDirectory(Path.Combine(plugins, "CameraDirectory")).FullName;
            string broken = Directory.CreateDirectory(Path.Combine(plugins, "BrokenManifest")).FullName;
            string configPath = Path.Combine(root, "plugins.json");
            try
            {
                if (hasManifest)
                    File.WriteAllText(Path.Combine(alias, "manifest.json"), """{"id":"another.plugin"}""");
                File.WriteAllText(Path.Combine(owner, "manifest.json"), """{"id":"Camera.Plugin"}""");
                File.WriteAllText(Path.Combine(broken, "manifest.json"), "{ broken json");
                File.WriteAllText(configPath, """{"Plugins":{"camera.plugin":{"Enabled":false},"brokenmanifest":{"Enabled":false}}}""");
                PluginLoaderConfig config = PluginLoaderConfig.Load(configPath);
                var recovered = StartupRecoveryPluginScanner.Scan(plugins, null, config).ToDictionary(item => item.DirectoryName);
                Assert.Equal(hasManifest, recovered["Camera.Plugin"].IsEnabled);
                Assert.False(recovered["CameraDirectory"].IsEnabled);
                Assert.False(recovered["BrokenManifest"].IsEnabled);

                var started = new List<string>();
                var report = await PluginLoader.LoadPluginsCoreAsync(plugins, null, null, started.Add, config, null);
                var byDirectory = report.Results.ToDictionary(result => result.Directory, StringComparer.OrdinalIgnoreCase);

                Assert.Equal(hasManifest ? new[] { "another.plugin" } : Array.Empty<string>(), started);
                Assert.Equal(hasManifest ? PluginLoadStatus.Failed : PluginLoadStatus.Disabled, byDirectory[alias].Status);
                Assert.Equal(PluginLoadStatus.Disabled, byDirectory[owner].Status);
                Assert.Equal(PluginLoadStatus.Disabled, byDirectory[broken].Status);
                Assert.False(config.Plugins["Camera.Plugin"].Enabled);
                Assert.Equal(hasManifest, config.Plugins.ContainsKey("another.plugin"));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void PluginAssemblyAvailabilityDetectsMissingDllWithoutThrowing()
        {
            string pluginDirectory = Path.Combine(Path.GetTempPath(), $"ColorVisionPluginLoaderTests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(pluginDirectory);
            try
            {
                string pluginDll = Path.Combine(pluginDirectory, "Camera.Plugin.dll");
                Assert.False(PluginLoader.IsPluginAssemblyAvailable(pluginDll));

                File.WriteAllBytes(pluginDll, [0, 1, 2, 3]);
                Assert.True(PluginLoader.IsPluginAssemblyAvailable(pluginDll));
            }
            finally
            {
                Directory.Delete(pluginDirectory, recursive: true);
            }
        }
    }
}
