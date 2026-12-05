using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.ImageEditor.Presentation.PseudoColor;
using Newtonsoft.Json.Linq;
using System.IO;

namespace ColorVision.UI.Tests;

public class CameraPseudoColorRangePreferenceTests
{
    [Fact]
    public void DefaultsOnAndRestoresExplicitOffFromDiskForTheSameCamera()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-CameraPseudoColor-");
        try
        {
            string path = Path.Combine(directory.FullName, "ColorVisionConfig.json");
            var handler = new ConfigHandler { ConfigFilePath = path };
            var legacyConfig = new DisplayConfigManager { Object = JObject.Parse("""{"camera-a":{},"camera-b":{}}""") };
            Assert.True(handler.TrySave(legacyConfig, out string error), error);
            handler.LoadConfigs();
            var manager = handler.GetRequiredService<DisplayConfigManager>();
            var state = new PseudoColorState { IsAutoSetRange = false };
            int saveCount = 0;
            using (var preference = new CameraPseudoColorRangePreference(state, manager.GetDisplayConfig<DisplayCameraConfig>("camera-a"), () =>
            {
                Assert.True(handler.TrySave(manager, out string saveError), saveError);
                saveCount++;
            }))
            {
                Assert.True(state.IsAutoSetRange);
                Assert.Equal(0, saveCount);
                state.IsAutoSetRange = false;
                Assert.Equal(1, saveCount);
            }

            var reloaded = new ConfigHandler { ConfigFilePath = path };
            reloaded.LoadConfigs();
            var reloadedManager = reloaded.GetRequiredService<DisplayConfigManager>();
            var reloadedState = new PseudoColorState { IsAutoSetRange = true };
            using var reloadedPreference = new CameraPseudoColorRangePreference(
                reloadedState, reloadedManager.GetDisplayConfig<DisplayCameraConfig>("camera-a"), () => saveCount++);
            Assert.False(reloadedState.IsAutoSetRange);
            Assert.True(reloadedManager.GetDisplayConfig<DisplayCameraConfig>("camera-b").PseudoColorAutoRange);
            Assert.Equal(1, saveCount);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SynchronizesViewsOnceAndDetachesClosedView()
    {
        var config = new DisplayCameraConfig();
        var result = new PseudoColorState();
        var local = new PseudoColorState();
        int saveCount = 0;
        using var resultPreference = new CameraPseudoColorRangePreference(result, config, () => saveCount++);
        using (var localPreference = new CameraPseudoColorRangePreference(local, config, () => saveCount++))
        {
            Assert.True(local.IsAutoSetRange);
            Assert.Equal(0, saveCount);

            local.IsAutoSetRange = false;
            local.IsAutoSetRange = false;
            local.SliderValueEnd = 100;
            Assert.False(result.IsAutoSetRange);
            Assert.Equal(1, saveCount);
        }

        local.IsAutoSetRange = true;
        Assert.False(config.PseudoColorAutoRange);
        Assert.False(result.IsAutoSetRange);
        Assert.Equal(1, saveCount);

        result.IsAutoSetRange = true;
        Assert.True(config.PseudoColorAutoRange);
        Assert.Equal(2, saveCount);
    }
}
