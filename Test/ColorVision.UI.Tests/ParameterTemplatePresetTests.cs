using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoExpTimeParam;
using ColorVision.Engine.Services.Devices.Camera.Templates.CameraRunParam;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI.BuildPoi;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class ParameterTemplatePresetTests
{
    [Fact]
    public void ReusedBusinessCodesOnlyExposePresetsForTheirStorageFormat()
    {
        var classic = new TemplateBuildPoi().GetCreatePresets().Select(preset => preset.Id).ToArray();
        var json = new ITemplateJson<TemplateJsonParam> { Code = "BuildPOI" }.GetCreatePresets().Select(preset => preset.Id).ToArray();
        Assert.Equal(["poi-quadrilateral-3x3"], classic);
        Assert.Equal(["aa-layout-3x3"], json);
        Assert.Equal(2, new TemplateAutoExpTime().GetCreatePresets().Count());
        Assert.Equal(2, new TemplateCameraRunParam().GetCreatePresets().Count());
        Assert.Empty(new ITemplateJson<TemplateJsonParam> { Code = "Camera.RunParams" }.GetCreatePresets());
    }

    [Fact]
    public void DetailPresetsMapByCaseSensitiveSymbolsAndNeverReuseSourceDatabaseIds()
    {
        foreach (string code in new[] { "Camera.RunParams", "auto_exp_time", "BuildPOI", "PoiOutput" })
        foreach (var preset in ParameterTemplatePresets.Read(code, ParameterTemplatePresets.DetailsKind))
        {
            var values = (JArray)JObject.Parse(preset.PayloadJson)["details"]!;
            var definitions = values.Select((value, index) => new SysDictionaryModDetaiModel
                { Id = 10000 + index, PId = 1000, Symbol = (string?)value["symbol"], DefaultValue = "unused" }).Reverse().ToArray();
            var rows = ParameterTemplatePresets.CreateDetails(preset, definitions);
            Assert.Equal(values.Count, rows.Count);
            foreach (var value in values)
            {
                int targetId = definitions.Single(definition => definition.Symbol == (string?)value["symbol"]).Id;
                var row = Assert.Single(rows, row => row.SysPid == targetId);
                Assert.Equal((string?)value["valueA"], row.ValueA);
                Assert.Equal((string?)value["valueB"], row.ValueB);
                Assert.Equal(0, row.Id);
                Assert.Equal(-1, row.Pid);
            }
            Assert.Throws<InvalidDataException>(() => ParameterTemplatePresets.CreateDetails(preset, definitions.Skip(1).ToArray()));
            Assert.All(definitions, definition => Assert.Equal("unused", definition.DefaultValue));
        }
        var xyz = JObject.Parse(ParameterTemplatePresets.Read("PoiOutput", ParameterTemplatePresets.DetailsKind).Single(p => p.Source.Id == "poi-output-xyz").PayloadJson);
        var channels = ((JArray)xyz["details"]!).ToDictionary(value => (string)value["symbol"]!, value => (string?)value["valueA"]);
        Assert.Equal("true", channels["XIsEnable"]);
        Assert.Equal("false", channels["xIsEnable"]);
        Assert.Equal("X.tif", channels["XFileName"]);
        Assert.Equal("x1.tif", channels["xFileName"]);
    }

    [Fact]
    public void ExposurePresetTitlesAgreeWithEveryChannelAndAutoExposureLimits()
    {
        var presets = ParameterTemplatePresets.Read("Camera.RunParams", ParameterTemplatePresets.DetailsKind);
        foreach (var (id, exposure) in new[] { ("camera-exposure-15ms", 15.67), ("camera-exposure-133ms", 133.33) })
        {
            var values = (JArray)JObject.Parse(presets.Single(preset => preset.Source.Id == id).PayloadJson)["details"]!;
            var exposureValues = values.Where(value => ((string)value["symbol"]!).StartsWith("ExpTime")).ToArray();
            Assert.Equal(4, exposureValues.Length);
            Assert.All(exposureValues, value => Assert.Equal(exposure, double.Parse((string)value["valueA"]!, CultureInfo.InvariantCulture)));
        }
        foreach (var (id, max) in new[] { ("camera-auto-exposure-2s", "2000"), ("camera-auto-exposure-60s", "60000") })
        {
            var values = (JArray)JObject.Parse(ParameterTemplatePresets.Read("auto_exp_time", ParameterTemplatePresets.DetailsKind).Single(p => p.Source.Id == id).PayloadJson)["details"]!;
            Assert.Equal(max, (string?)values.Single(value => (string?)value["symbol"] == "maxExpTime")["valueA"]);
        }
    }

    [Fact]
    public void ParameterCatalogContainsGuidanceAndNoAbsolutePathsOrEnabledDebugOutput()
    {
        int count = 0;
        foreach (string code in new[] { "Camera.RunParams", "auto_exp_time", "BuildPOI", "PoiOutput", "PoiAnalysis", "FindLightArea", "MTF" })
        foreach (var preset in BuiltInTemplateCatalog.Read(code))
        {
            count++;
            Assert.False(string.IsNullOrWhiteSpace(preset.Source.Guide?.ModuleGuide));
            Assert.False(string.IsNullOrWhiteSpace(preset.Source.Guide?.DeviceGuide));
            var payload = JObject.Parse(preset.PayloadJson);
            foreach (var token in payload.Descendants().OfType<JValue>().Where(value => value.Type == JTokenType.String))
            {
                string text = (string)token!;
                Assert.DoesNotMatch(@"^[A-Za-z]:[\\/]", text);
                Assert.False(text.StartsWith(@"\\"));
            }
            foreach (var debug in payload.SelectTokens("$..debugCfg.Debug")) Assert.False((bool)debug);
        }
        Assert.Equal(15, count);
    }
}
