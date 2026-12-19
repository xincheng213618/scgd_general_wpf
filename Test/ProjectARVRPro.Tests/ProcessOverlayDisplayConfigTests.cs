using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.POI;
using ProjectARVRPro.Process.W255;

namespace ProjectARVRPro.Tests;

public sealed class ProcessOverlayDisplayConfigTests
{
    [Fact]
    public void LegacyConfigJsonUsesTheSameOverlayDefaults()
    {
        Assert.Equal(PoiDisplayTemplateDefaults.Cie, JsonConvert.DeserializeObject<BlackProcessConfig>("{}")!.DisplayTemplate);
        Assert.Equal(PoiDisplayTemplateDefaults.Cie, JsonConvert.DeserializeObject<PoiDynamicProcessConfig>("{}")!.DisplayTemplate);
        Assert.Equal(PoiDisplayTemplateDefaults.Cie, JsonConvert.DeserializeObject<W255ProcessConfig>("{}")!.DisplayTemplate);
        Assert.Equal(PoiDisplayTemplateDefaults.Cie, JsonConvert.DeserializeObject<LuminanceChromaticityProcessConfig>("{}")!.DisplayTemplate);
        Assert.Equal(PoiDisplayTemplateDefaults.Luminance, JsonConvert.DeserializeObject<ChessboardProcessConfig>("{}")!.DisplayTemplate);
        Assert.Equal(PoiDisplayTemplateDefaults.Luminance, JsonConvert.DeserializeObject<ChessboardDynamicProcessConfig>("{}")!.DisplayTemplate);
        Assert.Equal(PoiDisplayTemplateDefaults.Luminance, JsonConvert.DeserializeObject<LuminanceChromaticityYWProcessConfig>("{}")!.DisplayTemplate);
    }
}
