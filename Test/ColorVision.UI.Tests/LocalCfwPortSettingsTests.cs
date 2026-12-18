using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ColorVision.UI.Tests;

public sealed class LocalCfwPortSettingsTests
{
    [Theory]
    [InlineData("")]
    [InlineData("COM13")]
    [InlineData("COM31")]
    public void RetiredCameraPortDoesNotResetSavedWheelSettings(string oldPort)
    {
        var manager = new DisplayConfigManager();
        var saved = JObject.Parse("""
            {"UseLocalCfwPort":true,"EnableCameraCompatibility":true,"WheelCount":2,
             "SecondWheelStart":6,"FirstWheelName":"ND","SecondWheelName":"光路",
             "FirstWheelTargetPortNum":2,"SecondWheelTargetPortNum":9,"PortNum":7,"TargetPortNum":8}
            """);
        saved["CameraCompatibilityPort"] = oldPort;
        manager.Object["wheel"] = saved;
        var display = manager.GetDisplayConfig<DisplayCfwPortConfig>("wheel");
        var config = new ConfigCfwPort { SzComName = "COM13", Ports = 12, BaudRate = 19200, Delay = 175 };
        var draft = CfwPortConfigurationDraft.From(config, display);
        LocalCfwPortConnection.From(draft).Validate();
        Assert.True(draft.UseLocalCfwPort);
        Assert.Equal((false, false), draft.Apply(config, display));
        draft.RetryCount++;
        Assert.Equal((true, false), draft.Apply(config, display));
        Assert.Equal(new LocalCfwPortConnection("COM13", 19200, 5000, 4, 12, 175), LocalCfwPortConnection.From(config));

        var restored = JsonConvert.DeserializeObject<DisplayConfigManager>(JsonConvert.SerializeObject(manager))!;
        var reloaded = restored.GetDisplayConfig<DisplayCfwPortConfig>("wheel");
        saved.Remove("EnableCameraCompatibility");
        saved.Remove("CameraCompatibilityPort");
        Assert.True(JToken.DeepEquals(saved, JObject.FromObject(reloaded)));
    }
}
