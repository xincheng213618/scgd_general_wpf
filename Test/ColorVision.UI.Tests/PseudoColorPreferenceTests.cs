using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Settings;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class PseudoColorPreferenceTests
{
    [Fact]
    public void ViewsSharingACameraRememberOnlyItsPaletteAndDetachWhenReassigned() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        var settings = new ConfigHandler { IsAutoSave = false };
        try
        {
            TestEnvironment.SetConfig(settings);
            using (var main = CalibratedRawDisplayTests.CreateView())
            using (var local = CalibratedRawDisplayTests.CreateView())
            {
                main.ConfigurationCode = local.ConfigurationCode = "Camera:A";
                var a = main.EditorContext.ProcessingContext.DisplayEffects.PseudoColor;
                var b = local.EditorContext.ProcessingContext.DisplayEffects.PseudoColor;
                a.ColormapTypes = ColormapTypes.COLORMAP_HOT;
                a.IsAutoSetRange = false;
                a.SliderValueStart = 12;
                Assert.Equal(ColormapTypes.COLORMAP_HOT, b.ColormapTypes);
                Assert.True(b.IsAutoSetRange);
                Assert.Equal(0, b.SliderValueStart);

                local.ConfigurationCode = "Camera:B";
                a.ColormapTypes = ColormapTypes.COLORMAP_VIRIDIS;
                Assert.Equal(ColormapTypes.COLORMAP_JET, b.ColormapTypes);
                local.ConfigurationCode = null;
                b.ColormapTypes = ColormapTypes.COLORMAP_TURBO;
                Assert.Equal(ColormapTypes.COLORMAP_VIRIDIS, a.ColormapTypes);
            }

            settings.LoadConfigs();
            using var reopened = CalibratedRawDisplayTests.CreateView();
            var state = reopened.EditorContext.ProcessingContext.DisplayEffects.PseudoColor;
            Assert.Equal(ColormapTypes.COLORMAP_JET, state.ColormapTypes);
            reopened.ConfigurationCode = "Camera:A";
            Assert.Equal(ColormapTypes.COLORMAP_VIRIDIS, state.ColormapTypes);
            Assert.True(state.IsAutoSetRange);
            Assert.Equal(0, state.SliderValueStart);
        }
        finally
        {
            TestEnvironment.SetConfig(previous);
            File.Delete(settings.ConfigFilePath);
        }
    });

    [Fact]
    public void ApplyingOrRestoringThePaletteDefaultLeavesRangeControlsAlone() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        var settings = new ConfigHandler { IsAutoSave = false };
        try
        {
            TestEnvironment.SetConfig(settings);
            using var source = CalibratedRawDisplayTests.CreateView();
            using var target = CalibratedRawDisplayTests.CreateView();
            target.ConfigurationCode = "Camera:A";
            var a = source.EditorContext.ProcessingContext.DisplayEffects.PseudoColor;
            var b = target.EditorContext.ProcessingContext.DisplayEffects.PseudoColor;
            a.ColormapTypes = ColormapTypes.COLORMAP_HOT;
            a.IsAutoSetRange = false;
            b.ColormapTypes = ColormapTypes.COLORMAP_BONE;
            Apply(source, SettingsText.SetAsDefault);
            Assert.Equal(ColormapTypes.COLORMAP_BONE, b.ColormapTypes);
            Apply(target, SettingsText.RestoreDefaults);
            Assert.Equal(ColormapTypes.COLORMAP_HOT, b.ColormapTypes);
            Assert.True(b.IsAutoSetRange);

            a.ColormapTypes = ColormapTypes.COLORMAP_TURBO;
            Apply(source, SettingsText.SetAsDefault);
            Assert.Equal(ColormapTypes.COLORMAP_HOT, b.ColormapTypes);
            using var next = CalibratedRawDisplayTests.CreateView();
            var fresh = next.EditorContext.ProcessingContext.DisplayEffects.PseudoColor;
            Assert.Equal(ColormapTypes.COLORMAP_TURBO, fresh.ColormapTypes);
            Assert.True(fresh.IsAutoSetRange);
        }
        finally
        {
            TestEnvironment.SetConfig(previous);
            File.Delete(settings.ConfigFilePath);
        }

        static void Apply(ImageView view, string title) =>
            ImageSettingsCatalog.Create(view).Single(e => e.CategoryId == ImageSettingsCategories.PseudoColor)
                .Actions.Single(a => a.Title == title).Execute();
    });
}
