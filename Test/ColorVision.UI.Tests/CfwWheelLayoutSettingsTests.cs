using ColorVision.Engine.Services.Devices.CfwPort;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ColorVision.UI.Tests;

public sealed class CfwWheelLayoutSettingsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayoutChangesOnlyPersistInThisComputersDisplaySettings(bool local)
    {
        var config = new ConfigCfwPort { Ports = 12, SzComName = "COM13", EnableVSPHub = true, VirtualPort1Name = "COM31" };
        var original = JObject.FromObject(config);
        var display = JsonConvert.DeserializeObject<DisplayCfwPortConfig>("{}")!;
        display.UseLocalCfwPort = local;
        var draft = CfwPortConfigurationDraft.From(config, display);
        Assert.Equal(1, draft.WheelCount);
        Assert.Equal(5, draft.SecondWheelStart);
        Assert.Equal("ND 1", draft.FirstWheelName);
        Assert.Equal("ND 2", draft.SecondWheelName);

        draft.WheelCount = 2;
        draft.FirstWheelName = " ND ";
        draft.SecondWheelName = "光路";
        draft.SecondWheelStart = 6;
        Assert.Null(draft.ValidateWheelLayout([0, 5, 6, 9]));
        Assert.True(JToken.DeepEquals(original, JObject.FromObject(draft)));
        Assert.Equal(1, display.WheelCount);
        Assert.Equal((false, true), draft.Apply(config, display));
        Assert.True(JToken.DeepEquals(original, JObject.FromObject(config)));
        var restored = JsonConvert.DeserializeObject<DisplayCfwPortConfig>(JsonConvert.SerializeObject(display))!;
        Assert.Equal(2, restored.WheelCount);
        Assert.Equal(6, restored.SecondWheelStart);
        Assert.Equal("ND", restored.FirstWheelName);
        Assert.Equal("光路", restored.SecondWheelName);
        Assert.Equal(local, restored.UseLocalCfwPort);
        Assert.False(restored.EnableCameraCompatibility);
    }

    [Fact]
    public void DualWheelValidationRequiresValidNamesAndAtLeastOneHolePerWheelWhenMapped()
    {
        var draft = CfwPortConfigurationDraft.From(new ConfigCfwPort { Ports = 12 }, new());
        draft.WheelCount = 2;
        Assert.Null(draft.ValidateWheelLayout(null));
        Assert.Null(draft.ValidateWheelLayout([4, 5]));
        Assert.NotNull(draft.ValidateWheelLayout([-1, 5, 9]));
        Assert.NotNull(draft.ValidateWheelLayout([0, 4, 12]));
        Assert.NotNull(draft.ValidateWheelLayout([]));
        draft.FirstWheelName = " ";
        Assert.NotNull(draft.ValidateWheelLayout(null));
        draft.FirstWheelName = "ND";
        draft.SecondWheelName = "";
        Assert.NotNull(draft.ValidateWheelLayout(null));
        draft.SecondWheelName = "光路";
        draft.SecondWheelStart = 0;
        Assert.NotNull(draft.ValidateWheelLayout(null));
        draft.SecondWheelStart = 12;
        Assert.NotNull(draft.ValidateWheelLayout(null));
        draft.WheelCount = 3;
        Assert.NotNull(draft.ValidateWheelLayout(null));
        draft.WheelCount = 1;
        Assert.Null(draft.ValidateWheelLayout([]));
    }

    [Fact]
    public void RenamingOneWheelPreservesConcurrentEditsAndSingleWheelKeepsHiddenValues()
    {
        var config = new ConfigCfwPort { Ports = 12 };
        var display = new DisplayCfwPortConfig { WheelCount = 2 };
        var draft = CfwPortConfigurationDraft.From(config, display);
        draft.FirstWheelName = "ND";
        display.SecondWheelName = "RGB";
        display.SecondWheelStart = 6;
        display.PortNum = 7;
        Assert.Equal((false, true), draft.Apply(config, display));
        Assert.Equal("ND", display.FirstWheelName);
        Assert.Equal("RGB", display.SecondWheelName);
        Assert.Equal(6, display.SecondWheelStart);
        Assert.Equal(7, display.PortNum);

        draft = CfwPortConfigurationDraft.From(config, display);
        draft.SecondWheelName = "";
        draft.WheelCount = 1;
        Assert.Equal((false, true), draft.Apply(config, display));
        Assert.Equal(1, display.WheelCount);
        Assert.Equal("RGB", display.SecondWheelName);
    }
}
