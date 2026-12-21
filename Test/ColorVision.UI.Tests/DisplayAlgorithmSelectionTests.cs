using ColorVision.Engine;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Templates.Jsons.DetectScreenDefects;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.Jsons.SFR2;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor;
using System.Windows;
using System.Windows.Controls;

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
            Submit(mtf.Config);
            var sfr = (AlgorithmSFR2)manager.CreateAlgorithm(typeof(AlgorithmSFR2), device);
            sfr.Config.SecondaryTemplate.SelectedIndex = 2;
            Submit(sfr.Config);
            var fov = (AlgorithmFOV2)manager.CreateAlgorithm(typeof(AlgorithmFOV2), device);
            fov.Config.Template.SelectedIndex = 1;
            Submit(fov.Config);

            ImageViewPreferences.Flush();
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
            Assert.Equal(-1, missingPoi.Config.SecondaryTemplate.SelectedIndex);
            Assert.Contains("Nine", missingPoi.Config.SecondaryTemplate.MissingMessage);
            missingPoi.Config.SecondaryTemplate.SelectedIndex = 0;
            Assert.Null(missingPoi.Config.SecondaryTemplate.MissingMessage);
            TemplateMTF2.Params.Add(new("V", new()));
            var ambiguous = (AlgorithmMTF2)manager.CreateAlgorithm(typeof(AlgorithmMTF2), device);
            Assert.Equal(-1, ambiguous.Config.Template.SelectedIndex);
            Assert.Contains("V", ambiguous.Config.Template.MissingMessage);
        }
        finally
        {
            (TemplateMTF2.Params, TemplatePoi.Params, TemplateDFOV.Params) = original;
            TestEnvironment.SetConfig(previous);
        }
    });

    [Fact]
    public void OnlyASubmittedPairUpdatesOtherIdleEditorsAndTheNextDeviceSelection() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        var original = (TemplateMTF2.Params, TemplatePoi.Params);
        try
        {
            var settings = new ConfigHandler { IsAutoSave = false };
            TestEnvironment.SetConfig(settings);
            TemplateMTF2.Params = [new("H", new()), new("V", new())];
            TemplatePoi.Params = [new("Horizontal", new()), new("Vertical", new()), new("Custom", new())];
            using var first = new DeviceAlgorithm(new SysResourceModel { Id = -2, Code = "algorithm-a", Value = "{}" });
            using var second = new DeviceAlgorithm(new SysResourceModel { Id = -3, Code = "algorithm-b", Value = "{}" });
            var manager = DisplayAlgorithmManager.GetInstance();
            var meta = manager.AlgorithmMetas.Single(meta => meta.Type == typeof(AlgorithmMTF2));
            DualTemplateDisplayAlgorithmConfig Open() => ((AlgorithmMTF2)manager.CreateAlgorithm(meta.Type, second)).Config;
            var idle = Open();
            var editing = Open();
            editing.SecondaryTemplate.SelectedIndex = 2;
            var source = Open();
            source.Template.SelectedIndex = 1;
            Assert.Equal("H", Open().Template.SelectedName);
            source.SecondaryTemplate.SelectedIndex = 1;
            Submit(source, MsgRecordState.Fail);
            Assert.Equal("H", idle.Template.SelectedName);
            Assert.Equal("Horizontal", Open().SecondaryTemplate.SelectedName);
            Submit(source);
            Assert.Equal("V", idle.Template.SelectedName);
            Assert.Equal("Vertical", idle.SecondaryTemplate.SelectedName);
            Assert.Equal("H", editing.Template.SelectedName);
            Assert.Equal("Custom", editing.SecondaryTemplate.SelectedName);
            ImageViewPreferences.Flush();
            settings.LoadConfigs();
            Submit(editing);
            Assert.Equal("Vertical", Open().SecondaryTemplate.SelectedName);
            var window = new DisplayAlgorithmWindow(meta, [first, second], "new.cvraw");
            try { Assert.Same(second, Assert.IsType<DisplayAlgorithmEditor>(window.Content).DeviceSelector.SelectedItem); }
            finally { window.Close(); }
            var unavailable = new DisplayAlgorithmWindow(meta, [first], "another.cvraw");
            try
            {
                var editor = Assert.IsType<DisplayAlgorithmEditor>(unavailable.Content);
                Assert.Null(editor.DeviceSelector.SelectedItem);
                Assert.Equal(Visibility.Visible, editor.DevicePanel.Visibility);
            }
            finally { unavailable.Close(); }
        }
        finally
        {
            (TemplateMTF2.Params, TemplatePoi.Params) = original;
            TestEnvironment.SetConfig(previous);
        }
    });

    [Fact]
    public void AnOptionalRoiCanBeClearedWithoutRestoringThePreviousChoice() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        var original = (TemplateDetectScreenDefects.Params, TemplatePoi.Params);
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            TemplateDetectScreenDefects.Params = [new("Screen", new())];
            TemplatePoi.Params = [new("Center", new())];
            using var device = new DeviceAlgorithm(new SysResourceModel { Id = -2, Code = "algorithm-a", Value = "{}" });
            DetectScreenDefectsDisplayAlgorithmConfig Open() => ((AlgorithmDetectScreenDefects)DisplayAlgorithmManager.GetInstance()
                .CreateAlgorithm(typeof(AlgorithmDetectScreenDefects), device)).Config;
            var initial = Open();
            initial.SecondaryTemplate.SelectedIndex = 0;
            Submit(initial);
            var selected = Open();
            Assert.Equal("Center", selected.SecondaryTemplate.SelectedName);
            selected.SecondaryTemplate.SelectedIndex = -1;
            Assert.Null(selected.SecondaryTemplate.MissingMessage);
            Submit(selected);
            Assert.Equal(-1, Open().SecondaryTemplate.SelectedIndex);
        }
        finally
        {
            (TemplateDetectScreenDefects.Params, TemplatePoi.Params) = original;
            TestEnvironment.SetConfig(previous);
        }
    });

    private static void Submit(DisplayAlgorithmConfigBase config, MsgRecordState state = MsgRecordState.Sended)
    {
        var view = new DisplayAlgorithmControl(new OfflineAlgorithm(config, state));
        view.DetachCalculateButton().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private sealed class OfflineAlgorithm(DisplayAlgorithmConfigBase config, MsgRecordState state) : IDisplayAlgorithm
    {
        public string ImageFilePath { get; set; } = "frame.cvraw";
        public DisplayAlgorithmConfigBase Configuration => config;
        public MsgRecord Execute() => new() { MsgRecordState = state };
    }
}
