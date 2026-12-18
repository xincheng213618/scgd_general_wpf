using ColorVision.UI.Plugins;
using System.IO;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class PluginStateTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ColorVisionPluginState-");
    private string ConfigPath => Path.Combine(_root.FullName, "plugins.json");
    private string Plugins => Path.Combine(_root.FullName, "Plugins");

    private string Manifest(string folder, string json)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Plugins, folder)).FullName, "manifest.json");
        File.WriteAllText(path, json);
        return path;
    }

    private Task<PluginLoadReport> Scan(Action<string>? loading = null) =>
        PluginLoader.LoadPluginsCoreAsync(Plugins, null, null, loading, PluginLoaderConfig.Load(ConfigPath), null);

    [Theory]
    [InlineData("{broken")]
    [InlineData("{}")]
    [InlineData(null)]
    public async Task DisabledIdSurvivesAnUnreadableOrMissingManifestInAnAliasDirectory(string? damage)
    {
        const string valid = """{"id":"Camera.Plugin","dllpath":"Camera.dll","name":"Camera"}""";
        string manifest = Manifest("ArchiveAlias", valid);
        File.WriteAllText(ConfigPath, """{"Plugins":{"Camera.Plugin":{"Enabled":false}}}""");
        Assert.Equal(PluginLoadStatus.Disabled, Assert.Single((await Scan()).Results).Status);
        if (damage == null) File.Delete(manifest);
        else File.WriteAllText(manifest, damage);
        var loading = new List<string>();
        await Scan(loading.Add);
        File.WriteAllText(manifest, valid);
        var reloaded = Assert.Single((await Scan(loading.Add)).Results);
        Assert.Equal(PluginLoadStatus.Disabled, reloaded.Status);
        Assert.False(PluginLoaderConfig.Load(ConfigPath).Plugins["Camera.Plugin"].Enabled);
        Assert.Empty(loading);
    }

    [Fact]
    public async Task DuplicateManifestIdsAreRejectedBeforeAnyAssemblyIsAttempted()
    {
        Manifest("FolderB", """{"id":" camera.Plugin ","dllpath":"B.dll"}""");
        Manifest("FolderA", """{"id":"Camera.Plugin","dllpath":"A.dll"}""");
        var loading = new List<string>();
        var report = await Scan(loading.Add);
        Assert.Empty(loading);
        Assert.Equal(2, report.Results.Count);
        Assert.All(report.Results, item =>
        {
            Assert.Equal(PluginLoadStatus.Failed, item.Status);
            Assert.Contains("FolderA", item.Detail);
            Assert.Contains("FolderB", item.Detail);
        });
        Assert.Empty(PluginLoaderConfig.Load(ConfigPath).Plugins);
    }

    [Fact]
    public void AStaleProcessExitDoesNotUndoAnotherInstancesDisable()
    {
        File.WriteAllText(ConfigPath, """{"Plugins":{"First":{"Enabled":true},"Second":{"Enabled":true}}}""");
        var a = PluginLoaderConfig.Load(ConfigPath);
        var b = PluginLoaderConfig.Load(ConfigPath);
        a.Plugins["First"].Enabled = false;
        a.Save();
        b.Plugins["Second"].Enabled = false;
        b.Save();
        a.Save();
        var saved = PluginLoaderConfig.Load(ConfigPath);
        Assert.False(saved.Plugins["First"].Enabled);
        Assert.False(saved.Plugins["Second"].Enabled);
        saved.Plugins["Second"].Enabled = true;
        saved.Save();
        Assert.True(PluginLoaderConfig.Load(ConfigPath).Plugins["Second"].Enabled);
    }

    [Fact]
    public void LatestDisabledStateIsRecoverableWhenThePrimaryIsTruncated()
    {
        var config = PluginLoaderConfig.Load(ConfigPath);
        config.Plugins["Camera"] = new PluginInfo { Enabled = false };
        config.Save();
        File.WriteAllText(ConfigPath, "{truncated");
        var restored = PluginLoaderConfig.Load(ConfigPath);
        Assert.False(restored.Plugins["Camera"].Enabled);
        restored.Save();
        Assert.False(PluginLoaderConfig.Load(ConfigPath).Plugins["Camera"].Enabled);
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));
    }

    [Fact]
    public async Task UnrecoverableStateNeverSilentlyEnablesPluginsOrOverwritesEvidence()
    {
        const string invalid = "{truncated";
        File.WriteAllText(ConfigPath, invalid);
        Manifest("Camera", """{"id":"Camera","dllpath":"Camera.dll"}""");
        var loading = new List<string>();
        var report = await Scan(loading.Add);
        Assert.Empty(loading);
        Assert.True(report.HasFailures);
        Assert.Equal(invalid, File.ReadAllText(ConfigPath));
    }

    [Theory]
    [InlineData("9999.0")]
    [InlineData("not-a-version")]
    public async Task IncompatibleHostRequirementIsRejectedBeforeLoading(string minimum)
    {
        Manifest("Camera", $$$"""{"id":"Camera","requires":"{{{minimum}}}"}""");
        File.WriteAllText(Path.Combine(Plugins, "Camera", "Camera.dll"), "not executable");
        var failure = Assert.Single((await Scan()).Failures);
        Assert.Contains(minimum, failure.Detail);
        Assert.Contains("requires host", failure.Detail);
        Assert.Null(failure.Error);
    }

    [Fact]
    public async Task EntryDepsWinsOverOtherFilesAndSelectsRuntimeAndPackageByName()
    {
        string manifest = Manifest("Alias", """{"id":"Camera","dllpath":"Camera.dll","version":"3.2.1"}""");
        string folder = Path.GetDirectoryName(manifest)!;
        File.WriteAllText(Path.Combine(folder, "Camera.dll"), "not executable");
        File.WriteAllText(Path.Combine(folder, "Other.deps.json"), "broken");
        File.WriteAllText(Path.Combine(folder, "Camera.deps.json"), """
            {
              "runtimeTarget": {"name":"host"},
              "targets": {
                "other": {"Camera/1": {"dependencies":{"Other":"1"}}},
                "host": {
                  "Other/1": {"dependencies":{"Other":"1"}},
                  "Camera/1": {"dependencies":{"ColorVision.MissingDependencyProbe":"99.1"}}
                }
              }
            }
            """);
        var config = PluginLoaderConfig.Load(ConfigPath);
        var result = await PluginLoader.LoadPluginsCoreAsync(Plugins, null, null, null, config, null);
        var failure = Assert.Single(result.Failures);
        Assert.Contains("ColorVision.MissingDependencyProbe", failure.Detail);
        var plugin = config.Plugins["Camera"];
        Assert.Null(plugin.Assembly);
        Assert.True(plugin.IsInstalled);
        Assert.Equal(folder, plugin.PluginDirectory);
        Assert.Equal("Alias", plugin.DirectoryName);
    }

    [Fact]
    public async Task MultipleUnrelatedDepsFilesCannotBypassPreflight()
    {
        string manifest = Manifest("Camera", """{"id":"Camera"}""");
        string folder = Path.GetDirectoryName(manifest)!;
        File.WriteAllText(Path.Combine(folder, "Camera.dll"), "not executable");
        foreach (string name in new[] { "A", "B" })
            File.WriteAllText(Path.Combine(folder, name + ".deps.json"), "{}");
        var result = await Scan();
        Assert.Contains("Multiple dependency files", Assert.Single(result.Failures).Detail);
    }

    [Theory]
    [InlineData("../other.dll")]
    [InlineData("bin/../other.dll")]
    [InlineData("D:\\folder\\other.dll")]
    [InlineData("other.txt")]
    public void EntryMustBeAnInternalDll(string name)
    {
        Assert.Throws<InvalidDataException>(() =>
            PluginInstallation.GetEntryPath(_root.FullName, new PluginManifest { DllName = name }));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
