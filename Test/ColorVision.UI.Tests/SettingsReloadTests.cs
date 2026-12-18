using ColorVision.UI.Desktop.Settings;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class SettingsReloadTests
{
    [Fact]
    public void EarlyReadThenRegistrationAndReloadUseTheCurrentSource()
    {
        var before = ConfigService.Instance;
        var service = new Service();
        try
        {
            ConfigService.SetInstance(service);
            var handler = new AssemblyHandler(registeredAssembliesOnly: true);
            var manager = new ConfigSettingManager(handler);
            Assert.Empty(manager.GetAllSettings());
            handler.RegisterAssembly(new TestModule("settings", () => [typeof(Options<int>), typeof(Provider<int>)]));
            var full = manager.GetAllSettings();
            Assert.Equal(2, full.Count);
            Assert.Same(full, manager.GetAllSettings());
            var old = service.Options;
            Assert.Contains(full, item => ReferenceEquals(item.Source, old));
            service.LoadConfigs();
            var current = manager.GetAllSettings();
            Assert.NotSame(full, current);
            Assert.DoesNotContain(current, item => ReferenceEquals(item.Source, old));
            Assert.Contains(current, item => ReferenceEquals(item.Source, service.Options));

            var replacement = new Service();
            ConfigService.SetInstance(replacement);
            var fresh = manager.GetAllSettings();
            Assert.Contains(fresh, item => ReferenceEquals(item.Source, replacement.Options));
            service.LoadConfigs();
            Assert.Same(fresh, manager.GetAllSettings());
            manager.InvalidateCache();
            Assert.NotSame(fresh, manager.GetAllSettings());
        }
        finally { ConfigService.SetInstance(before); }
    }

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
    public void AlreadyOpenSettingsRebindOnReloadAndAuditOnlyChangesToTheCurrentSource()
    {
        WpfTestHost.Invoke(() =>
        {
            var before = ConfigService.Instance;
            var service = new Service();
            var styles = new ResourceDictionary
            {
                ["TextBox.Small"] = new Style(typeof(TextBox)),
                ["SettingsComboBoxStyle"] = new Style(typeof(ComboBox))
            };
            var dictionaries = Application.Current.Resources.MergedDictionaries;
            dictionaries.Add(styles);
            SettingWindow? window = null;
            try
            {
                ConfigService.SetInstance(service);
                var handler = new AssemblyHandler(registeredAssembliesOnly: true);
                handler.RegisterAssembly(new TestModule("settings", () => [typeof(Options<int>)]));
                window = new SettingWindow(null, new ConfigSettingManager(handler))
                {
                    ShowInTaskbar = false, ShowActivated = false, Opacity = 0
                };
                window.BeginChangeAudit();
                window.Show();
                Drain();
                window.SearchTextBox.Text = "sample option";
                var old = service.Options;
                var original = GetToggle(window.SettingsContentPanel);
                original.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.True(old.Enabled);
                Assert.Single(window.ChangeAudit!.GetChanges());

                service.LoadConfigs();
                Drain();
                var after = GetToggle(window.SettingsContentPanel);
                Assert.NotSame(original, after);
                Assert.Equal("sample option", window.SearchTextBox.Text);
                Assert.False(after.IsChecked);
                Assert.Empty(window.ChangeAudit!.GetChanges());
                after.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.True(service.Options.Enabled);
                Assert.Single(window.ChangeAudit.GetChanges());

                window.Close();
                Drain();
                var audit = window.ChangeAudit;
                service.LoadConfigs();
                Drain();
                Assert.Same(audit, window.ChangeAudit);
                window = null;
            }
            finally
            {
                window?.Close();
                dictionaries.Remove(styles);
                ConfigService.SetInstance(before);
            }
        });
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

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static ToggleButton GetToggle(DependencyObject parent) => Assert.Single(Descendants(parent).OfType<ToggleButton>());
    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    public sealed class Options<T> : IConfig
    {
        [ConfigSetting(Name = "Sample option")]
        public bool Enabled { get; set; }
    }

    private sealed class Provider<T> : IConfigSettingProvider
    {
        public IEnumerable<ConfigSettingMetadata> GetConfigSettings() => [new() { Name = "additional" }];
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
