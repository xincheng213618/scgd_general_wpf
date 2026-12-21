using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.Jsons.SFR2;
using ColorVision.Engine.Templates.POI;

namespace ColorVision.UI.Tests;

public sealed class DisplayAlgorithmSelectionTests
{
    [Fact]
    public void ReopeningRestoresEachAlgorithmsTemplatesByNameAndUsesTheCurrentImage() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        var original = (TemplateMTF2.Params, TemplatePoi.Params, TemplateDFOV.Params);
        try
        {
            var settings = new ConfigHandler { IsAutoSave = false };
            TestEnvironment.SetConfig(settings);
            TemplateMTF2.Params = [new("H", new()), new("V", new())];
            TemplatePoi.Params = [new("Center", new()), new("Nine", new()), new("Five", new())];
            TemplateDFOV.Params = [new("A", new()), new("B", new())];
            using var device = new DeviceAlgorithm(new SysResourceModel { Id = -2, Code = "algorithm-a", Value = "{}" });
            var manager = DisplayAlgorithmManager.GetInstance();
            var mtf = (AlgorithmMTF2)manager.CreateAlgorithm(typeof(AlgorithmMTF2), device, "first.cvraw");
            mtf.Config.Template.SelectedIndex = 1;
            mtf.Config.SecondaryTemplate.SelectedIndex = 1;
            var sfr = (AlgorithmSFR2)manager.CreateAlgorithm(typeof(AlgorithmSFR2), device);
            sfr.Config.SecondaryTemplate.SelectedIndex = 2;
            var fov = (AlgorithmFOV2)manager.CreateAlgorithm(typeof(AlgorithmFOV2), device);
            fov.Config.Template.SelectedIndex = 1;

            settings.SaveConfigs(settings.ConfigFilePath);
            settings.LoadConfigs();
            TemplateMTF2.Params.Insert(0, new("Other", new()));
            TemplatePoi.Params.Move(2, 1);

            var reopened = (AlgorithmMTF2)manager.CreateAlgorithm(typeof(AlgorithmMTF2), device, "next.cvraw");
            Assert.Equal("next.cvraw", reopened.ImageFilePath);
            Assert.Equal("V", reopened.Config.Template.SelectedName);
            Assert.Equal("Nine", reopened.Config.SecondaryTemplate.SelectedName);
            Assert.Equal("Five", ((AlgorithmSFR2)manager.CreateAlgorithm(typeof(AlgorithmSFR2), device)).Config.SecondaryTemplate.SelectedName);
            Assert.Equal("B", ((AlgorithmFOV2)manager.CreateAlgorithm(typeof(AlgorithmFOV2), device)).Config.Template.SelectedName);

            using var other = new DeviceAlgorithm(new SysResourceModel { Id = -3, Code = "algorithm-b", Value = "{}" });
            Assert.Equal("Center", ((AlgorithmMTF2)manager.CreateAlgorithm(typeof(AlgorithmMTF2), other)).Config.SecondaryTemplate.SelectedName);
            TemplatePoi.Params.RemoveAt(2);
            var missingPoi = (AlgorithmMTF2)manager.CreateAlgorithm(typeof(AlgorithmMTF2), device);
            Assert.Equal("V", missingPoi.Config.Template.SelectedName);
            Assert.Equal("Center", missingPoi.Config.SecondaryTemplate.SelectedName);
        }
        finally
        {
            (TemplateMTF2.Params, TemplatePoi.Params, TemplateDFOV.Params) = original;
            TestEnvironment.SetConfig(previous);
        }
    });
}
