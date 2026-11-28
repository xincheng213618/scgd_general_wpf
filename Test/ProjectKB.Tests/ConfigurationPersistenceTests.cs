using ProjectKB.Auth;
using System.IO;
using System.Text;
using Xunit;

namespace ProjectKB.Tests;

public sealed class ConfigurationPersistenceTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-Configuration-");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidRecipeDoesNotRewriteEitherFileOrFallBackToLegacy(bool invalidOverrides)
    {
        string overrides = FilePath("recipes.json");
        string defaults = FilePath("defaults.json");
        string legacy = FilePath("legacy.json");
        File.WriteAllText(overrides, invalidOverrides ? "{ invalid" : "{\n  \"Current\": {}\n}", Encoding.UTF8);
        File.WriteAllText(defaults, invalidOverrides ? "{\n  \"EnableAvgLvLimit\": true\n}" : "null", Encoding.UTF8);
        File.WriteAllText(legacy, "{\"Legacy\": {}}", Encoding.UTF8);
        byte[] originalOverrides = File.ReadAllBytes(overrides);
        byte[] originalDefaults = File.ReadAllBytes(defaults);

        var manager = new RecipeManager(overrides, defaults, legacy);
        manager.Save();

        Assert.NotNull(manager.LoadError);
        Assert.DoesNotContain("Legacy", manager.RecipeConfigs.Keys);
        Assert.Equal(originalOverrides, File.ReadAllBytes(overrides));
        Assert.Equal(originalDefaults, File.ReadAllBytes(defaults));
    }

    [Fact]
    public void MissingRecipeMigratesLegacyWithoutRewritingItAndInitializesDefaults()
    {
        string overrides = FilePath("recipes.json");
        string defaults = FilePath("defaults.json");
        string legacy = FilePath("legacy.json");
        File.WriteAllText(legacy, "{ \"Legacy fixture\": { \"EnableAvgLvLimit\": true } }", Encoding.UTF8);
        byte[] originalLegacy = File.ReadAllBytes(legacy);

        var manager = new RecipeManager(overrides, defaults, legacy);

        Assert.Null(manager.LoadError);
        Assert.True(manager.RecipeConfigs["Legacy fixture"].EnableAvgLvLimit);
        Assert.True(RecipeManager.LoadFromFile(overrides)!["Legacy fixture"].EnableAvgLvLimit);
        Assert.True(File.Exists(defaults));
        Assert.Equal(originalLegacy, File.ReadAllBytes(legacy));
    }

    [Fact]
    public void SummaryLockedAtStartupCannotBeOverwrittenAfterTheLockClears()
    {
        string path = FilePath("summary.json");
        File.WriteAllText(path, "{ \"Stage\": \"test-stage\" }", Encoding.UTF8);
        byte[] original = File.ReadAllBytes(path);

        SummaryManager manager;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) manager = new SummaryManager(path);
        Assert.NotNull(manager.LoadError);
        manager.Save();

        Assert.Equal(original, File.ReadAllBytes(path));
        var reopened = new SummaryManager(path);
        Assert.Null(reopened.LoadError);
        Assert.Equal("test-stage", reopened.Summary.Stage);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("{ invalid")]
    [InlineData("{}")]
    public void InvalidAuthRemainsLockedAndNeverReinitializesExistingFile(string content)
    {
        string path = FilePath("auth.json");
        File.WriteAllText(path, content, Encoding.UTF8);
        byte[] original = File.ReadAllBytes(path);

        var config = new KBAuthConfig(path);
        config.EnsureInitialized();

        Assert.NotNull(config.LoadError);
        Assert.True(config.EnablePermissionControl);
        Assert.False(config.VerifyCredentials(KBAuthConfig.DefaultUserName, KBAuthConfig.DefaultPassword));
        Assert.False(config.TrySetPermissionControl(false));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void FirstAuthLoadCreatesDefaultsAndStaleSaveKeepsTheCurrentPermissionState()
    {
        string path = FilePath("auth.json");
        var initialized = new KBAuthConfig(path);
        initialized.EnsureInitialized();
        Assert.Null(initialized.LoadError);
        Assert.True(initialized.VerifyCredentials(KBAuthConfig.DefaultUserName, KBAuthConfig.DefaultPassword));
        Assert.True(initialized.TrySetPermissionControl(true));

        var otherInstance = new KBAuthConfig(path);
        otherInstance.EnsureInitialized();
        Assert.Null(otherInstance.LoadError);
        Assert.True(otherInstance.EnablePermissionControl);
        Assert.True(otherInstance.TrySetIdleTimeout(20));
        byte[] current = File.ReadAllBytes(path);

        Assert.False(initialized.TrySetPermissionControl(false));
        Assert.True(initialized.EnablePermissionControl);
        Assert.Equal(current, File.ReadAllBytes(path));
    }

    private string FilePath(string name) => Path.Combine(directory.FullName, name);

    public void Dispose()
    {
        foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
        directory.Delete();
    }
}
