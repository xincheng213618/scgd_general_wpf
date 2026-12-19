using System.IO;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class SettingsReloadTests
{
    [Fact]
    public void OneFailingObserverDoesNotPreventRebindingOrTurnAReloadIntoASaveError()
    {
        var before = ConfigService.Instance;
        var service = new Service();
        ConfigService.SetInstance(service);
        int updates = 0;
        void Throw(object? sender, EventArgs e) => throw new InvalidOperationException("synthetic");
        void Record(object? sender, EventArgs e) => updates++;
        ConfigService.ConfigurationsChanged += Throw;
        ConfigService.ConfigurationsChanged += Record;
        try
        {
            service.LoadConfigs();
            Assert.Equal(1, updates);
        }
        finally
        {
            ConfigService.ConfigurationsChanged -= Throw;
            ConfigService.ConfigurationsChanged -= Record;
            ConfigService.SetInstance(before);
        }
    }

    [Fact]
    public void EditingARebuiltSettingSurvivesTheNextDiskLoad()
    {
        var before = ConfigService.Instance;
        var directory = Directory.CreateTempSubdirectory("SettingReload-");
        try
        {
            var service = new ConfigHandler
            {
                IsAutoSave = false,
                ConfigFilePath = Path.Combine(directory.FullName, "config.json"),
                BackupFolderPath = directory.FullName
            };
            ConfigService.SetInstance(service);
            var handler = new AssemblyHandler(registeredAssembliesOnly: true);
            handler.RegisterAssembly(new TestModule("settings", () => [typeof(Options<int>)]));
            var manager = new ConfigSettingManager(handler);
            var old = Assert.IsType<Options<int>>(Assert.Single(manager.GetAllSettings()).Source);
            service.SaveConfigs();
            service.LoadConfigs();
            var current = Assert.IsType<Options<int>>(Assert.Single(manager.GetAllSettings()).Source);
            Assert.NotSame(old, current);
            current.Enabled = true;
            service.SaveConfigs();
            service.LoadConfigs();
            Assert.True(service.GetRequiredService<Options<int>>().Enabled);
            Assert.False(old.Enabled);
        }
        finally
        {
            ConfigService.SetInstance(before);
            directory.Delete(recursive: true);
        }
    }

    public sealed class Options<T> : IConfig
    {
        [ConfigSetting(Name = "Sample option")]
        public bool Enabled { get; set; }
    }

    private sealed class Service : IConfigService, IConfigReloadNotifier
    {
        public Options<int> Options { get; private set; } = new();
        public event EventHandler? ConfigsReloaded;
        public IConfig GetRequiredService(Type type) => type == typeof(Options<int>) ? Options : throw new ArgumentException(type.Name);
        public T GetRequiredService<T>() where T : IConfig => (T)GetRequiredService(typeof(T));
        public void SaveConfigs() { }
        public void Save<T>() where T : IConfig { }
        public void LoadConfigs()
        {
            Options = new();
            ConfigsReloaded?.Invoke(this, EventArgs.Empty);
        }
    }
}
