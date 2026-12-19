using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed partial class CopilotProviderSettingsTests
{
    [Fact]
    public void SaveAndReloadPreservesGroupedModelsAndEncryptsSharedCredentials()
    {
        var file = Path.Combine(Path.GetTempPath(), "copilot-provider-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var config = new CopilotConfig { SchemaVersion = CopilotConfig.CurrentSchemaVersion, McpEnabled = false, McpBearerToken = "test" };
            config.EnsureInitialized();
            var handler = new ConfigHandler { ConfigFilePath = file };
            handler.Configs[typeof(CopilotConfig)] = config;
            using var settings = new CopilotSettingsViewModel(handler, new CopilotChatState());
            settings.AddProvider(settings.ConnectProviderOptions.First(option => !option.IsLocalCodex && option.VendorType == CopilotVendorType.OpenAI));
            settings.SelectedProvider!.ApiKey = "synthetic-provider-secret";
            settings.SelectedProvider.Name = "Work account";
            settings.SelectedProvider.Models[1].IsEnabled = true;
            settings.SelectedProvider.Models[0].MaxTokens = 4096;
            Assert.True(settings.Save(), settings.SettingsStatusText);
            Assert.DoesNotContain("synthetic-provider-secret", File.ReadAllText(file));
            var loadedHandler = new ConfigHandler { ConfigFilePath = file };
            loadedHandler.LoadConfigs();
            using var loaded = new CopilotSettingsViewModel(loadedHandler, new CopilotChatState());
            var provider = Assert.Single(loaded.Providers);
            Assert.Equal("Work account", provider.Name);
            Assert.Equal("synthetic-provider-secret", provider.ApiKey);
            Assert.Equal(2, provider.Models.Count(model => model.IsEnabled));
            Assert.Equal(4096, provider.Models[0].MaxTokens);
            loaded.DeleteProvider();
            Assert.True(loaded.Save(), loaded.SettingsStatusText);
            loadedHandler.LoadConfigs();
            Assert.Empty(loadedHandler.GetRequiredService<CopilotConfig>().Profiles);
        }
        finally
        {
            File.Delete(file);
            File.Delete(file + ".bak");
        }
    }
}
