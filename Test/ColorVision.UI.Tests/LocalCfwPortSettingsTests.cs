using ColorVision.Engine.Services.Devices.CfwPort;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ColorVision.UI.Tests;

public sealed class LocalCfwPortSettingsTests
{
    [Fact]
    public void LegacyHubOnlySuggestsTheFirstPortUntilExplicitlyEnabled()
    {
        var config = new ConfigCfwPort
        {
            SzComName = "COM13", EnableVSPHub = true, VirtualPort1Name = "COM31", VirtualPort2Name = "COM33"
        };
        var original = JObject.FromObject(config);
        var display = JsonConvert.DeserializeObject<DisplayCfwPortConfig>("""{"UseLocalCfwPort":true,"PortNum":2}""")!;
        var draft = CfwPortConfigurationDraft.From(config, display);

        Assert.False(draft.EnableCameraCompatibility);
        Assert.Equal("COM31", draft.CameraCompatibilityPort);
        Assert.Equal((false, false), draft.Apply(config, display));
        Assert.Empty(display.CameraCompatibilityPort);

        draft.EnableCameraCompatibility = true;
        Assert.False(display.EnableCameraCompatibility);
        Assert.True(JToken.DeepEquals(original, JObject.FromObject(draft)));
        Assert.Equal((false, true), draft.Apply(config, display));
        Assert.True(JToken.DeepEquals(original, JObject.FromObject(config)));
        var restored = JsonConvert.DeserializeObject<DisplayCfwPortConfig>(JsonConvert.SerializeObject(display))!;
        Assert.True(restored.EnableCameraCompatibility);
        Assert.Equal("COM31", restored.CameraCompatibilityPort);
        Assert.Equal(2, restored.PortNum);
    }

    [Fact]
    public void LocalOverrideSurvivesServiceModeAndDoesNotChangeTheLegacyHub()
    {
        var config = new ConfigCfwPort { VirtualPort1Name = "COM31" };
        var display = new DisplayCfwPortConfig { UseLocalCfwPort = true };
        var draft = CfwPortConfigurationDraft.From(config, display);
        draft.CameraCompatibilityPort = " com41 ";
        draft.EnableCameraCompatibility = true;
        Assert.Equal((false, true), draft.Apply(config, display));

        draft = CfwPortConfigurationDraft.From(config, display);
        draft.UseLocalCfwPort = false;
        Assert.Equal((false, true), draft.Apply(config, display));
        Assert.Equal("COM41", CfwPortConfigurationDraft.From(config, display).CameraCompatibilityPort);
        Assert.Equal("COM31", config.VirtualPort1Name);
        Assert.False(config.EnableVSPHub);
    }
}
