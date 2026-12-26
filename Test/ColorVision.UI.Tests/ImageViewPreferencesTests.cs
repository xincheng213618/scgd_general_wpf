using ColorVision.Common.MVVM;
using ColorVision.Engine.Media;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.ImageEditor.Settings;
using ColorVision.ImageEditor.Tif;
using ColorVision.Core;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class ImageViewPreferencesTests
{
    [Fact]
    public async Task NamedChangesAreSavedWhileTheViewIsStillOpen()
    {
        var previous = ConfigService.Instance;
        var settings = new ConfigHandler { IsAutoSave = false };
        ImageView? view = null;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                TestEnvironment.SetConfig(settings);
                view = CalibratedRawDisplayTests.CreateView();
                view.ConfigurationCode = "Preview";
                view.Preferences.Profile<Options>().Values = [81];
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(settings.ConfigFilePath)) await Task.Delay(50, timeout.Token);
            WpfTestHost.Invoke(() =>
            {
                settings.LoadConfigs();
                Assert.Equal(81, Assert.Single(view!.Preferences.Profile<Options>().Values));
            });
        }
        finally
        {
            WpfTestHost.Invoke(() =>
            {
                view?.Dispose();
                TestEnvironment.SetConfig(previous);
            });
            File.Delete(settings.ConfigFilePath);
        }
    }

    [Fact]
    public void AProfileStartsFromACopyAndResetRemovesItsOverrideAcrossRestarts() => WithPreferences(settings =>
    {
        using var first = CalibratedRawDisplayTests.CreateView();
        using var second = CalibratedRawDisplayTests.CreateView();
        first.ConfigurationCode = " Camera:1 ";
        second.ConfigurationCode = "Camera:1";
        var global = first.Preferences.Global<Options>();
        global.Values = [3, 5];
        var local = first.Preferences.Profile<Options>();
        local.Values[0] = 13;
        Assert.Equal(3, global.Values[0]);
        local.Values = [13, 5];
        Assert.Equal(13, second.Preferences.Profile<Options>().Values[0]);
        second.ConfigurationCode = null;
        second.Preferences.Profile<Options>().Values = [17];
        ImageViewPreferences.Flush();
        settings.LoadConfigs();
        Assert.Equal(3, second.Preferences.Profile<Options>().Values[0]);
        Assert.Equal(13, first.Preferences.Profile<Options>().Values[0]);
        local.Values = [27];
        first.Preferences.ResetProfile<Options>();
        first.Preferences.Global<Options>().Values = [42];
        Assert.Equal(3, first.Preferences.Profile<Options>().Values[0]);
        ImageViewPreferences.Flush();
        settings.LoadConfigs();
        Assert.Equal(42, first.Preferences.Profile<Options>().Values[0]);
    });

    [Fact]
    public void GlobalZoomAndProfileFiltersSurviveReloadWithoutSavingUnnamedChanges() => WithPreferences(settings =>
    {
        using var left = CalibratedRawDisplayTests.CreateView();
        using var right = CalibratedRawDisplayTests.CreateView();
        left.ConfigurationCode = right.ConfigurationCode = "Main";
        var first = left.EditorContext.ProcessingContext.DisplayEffects.Shader.State;
        var second = right.EditorContext.ProcessingContext.DisplayEffects.Shader.State;
        left.MaxZoom = 63;
        Assert.Equal(63, right.MaxZoom);
        first.Brightness = 0.3;
        Assert.Equal(0.3, second.Brightness);
        right.ConfigurationCode = null;
        second.Brightness = -0.1;
        Assert.Equal(0.3, first.Brightness);
        ImageViewPreferences.Flush();
        settings.LoadConfigs();
        Assert.Equal(63, right.MaxZoom);
        Assert.Equal(0.3, first.Brightness);
        Assert.Equal(0, second.Brightness);
        right.MaxZoom = 88;
        Assert.Equal(88, left.MaxZoom);
    });

    [Fact]
    public void EditingReferenceLinesInAnUnnamedViewDoesNotChangeOtherViewsUntilExplicitlyMadeDefault() => WithPreferences(settings =>
    {
        using var first = CalibratedRawDisplayTests.CreateView();
        using var second = CalibratedRawDisplayTests.CreateView();
        var a = Line(first);
        var b = Line(second);
        ((ReferenceLineParam)a.Source).Angle = 38;
        Assert.Equal(0, ((ReferenceLineParam)b.Source).Angle);
        a.Actions.Single(action => action.Title == SettingsText.SetAsDefault).Execute();
        Assert.Equal(0, ((ReferenceLineParam)b.Source).Angle);
        b.Actions.Single(action => action.Title == SettingsText.RestoreDefaults).Execute();
        Assert.Equal(38, ((ReferenceLineParam)b.Source).Angle);
        ((ReferenceLineParam)a.Source).Angle = 76;
        settings.LoadConfigs();
        using var next = CalibratedRawDisplayTests.CreateView();
        Assert.Equal(38, ((ReferenceLineParam)Line(next).Source).Angle);

        static ImageViewSettingsEntry Line(ImageView view) =>
            ImageSettingsCatalog.Create(view).Single(entry => entry.Id == ToolReferenceLine.ProfileToolId);
    });

    [Fact]
    public void ProbeSamplingFollowsTheSelectedProfileAndKeepsTheAnonymousCopyPrivate() => WithPreferences(settings =>
    {
        using var first = CalibratedRawDisplayTests.CreateView();
        using var second = CalibratedRawDisplayTests.CreateView();
        first.Preferences.Global<CvcieMouseProbeOptions>().Radius = 14;
        first.Preferences.Profile<CvcieMouseProbeOptions>().Radius = 5;
        Assert.Equal(14, second.Preferences.Profile<CvcieMouseProbeOptions>().Radius);
        first.ConfigurationCode = second.ConfigurationCode = "Probe";
        first.Preferences.Profile<CvcieMouseProbeOptions>().Radius = 11;
        Assert.Equal(11, second.Preferences.Profile<CvcieMouseProbeOptions>().Radius);
        ImageViewPreferences.Flush();
        settings.LoadConfigs();
        first.ConfigurationCode = null;
        Assert.Equal(14, first.Preferences.Profile<CvcieMouseProbeOptions>().Radius);
        Assert.Equal(11, second.Preferences.Profile<CvcieMouseProbeOptions>().Radius);
    });

    [Fact]
    public void FilePreferencesStartFreshAndAreSharedByTheSettingsPageAndReaders() => WithPreferences(settings =>
    {
        File.WriteAllText(settings.ConfigFilePath, """
            {
              "ColorVision.ImageEditor.Tif.TifOpenConfig": {"ConvertGray32FloatToGray16OnOpen": false}
            }
            """);
        settings.LoadConfigs();
        using var first = CalibratedRawDisplayTests.CreateView();
        using var second = CalibratedRawDisplayTests.CreateView();
        var page = ImageSettingsCatalog.Create(first);
        var tiff = (TifOpenConfig)page.Single(e => e.Id == "tiff").Source;
        Assert.True(tiff.ConvertGray32FloatToGray16OnOpen);
        tiff.ConvertGray32FloatToGray16OnOpen = false;
        first.Preferences.Global<CvcieDisplayConfig>().EnableTrueColor = true;
        Assert.False(TifOpenConfig.Current.ConvertGray32FloatToGray16OnOpen);
        Assert.False(second.Preferences.Global<TifOpenConfig>().ConvertGray32FloatToGray16OnOpen);
        ImageViewPreferences.Flush();
        settings.LoadConfigs();
        Assert.True(CvcieDisplayConfig.Current.EnableTrueColor);
        ImageViewPreferences.ResetGlobal<TifOpenConfig>();
        ImageViewPreferences.Flush();
        settings.LoadConfigs();
        Assert.True(TifOpenConfig.Current.ConvertGray32FloatToGray16OnOpen);
    });

    [Fact]
    public void RealtimeFocusIsSharedOnlyWithinTheSameCameraAndRestoredByCameraCode() => WithPreferences(settings =>
    {
        static RealtimeFocusConfig For(string code) => DisplayConfigManager.Instance.GetDisplayConfig<DisplayCameraConfig>(code).RealtimeFocus;
        var camera = For("A");
        camera.IsEnabled = false;
        camera.Algorithm = FocusAlgorithm.Tenengrad;
        Assert.False(For("A").IsEnabled);
        Assert.True(For("B").IsEnabled);
        Assert.Equal(FocusAlgorithm.VarianceOfLaplacian, For("B").Algorithm);
        settings.Save<DisplayConfigManager>();
        settings.LoadConfigs();
        Assert.False(For("A").IsEnabled);
        Assert.Equal(FocusAlgorithm.Tenengrad, For("A").Algorithm);
        Assert.True(For("B").IsEnabled);
    });

    [Fact]
    public void SaveFailureCanBeRetriedWithoutRepeatingTheEdit() => WithPreferences(settings =>
    {
        var path = settings.ConfigFilePath;
        var options = ImageViewPreferences.GetGlobal<Options>();
        options.Values = [24];
        settings.ConfigFilePath = Path.GetDirectoryName(path)!;
        try { Assert.Throws<IOException>(ImageViewPreferences.Flush); }
        finally { settings.ConfigFilePath = path; }
        ImageViewPreferences.Flush();
        settings.LoadConfigs();
        Assert.Equal(24, Assert.Single(ImageViewPreferences.GetGlobal<Options>().Values));
    });

    private static void WithPreferences(Action<ConfigHandler> run) => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        var settings = new ConfigHandler { IsAutoSave = false };
        try
        {
            TestEnvironment.SetConfig(settings);
            run(settings);
        }
        finally
        {
            TestEnvironment.SetConfig(previous);
            File.Delete(settings.ConfigFilePath);
        }
    });

    private sealed class Options : ViewModelBase
    {
        public int[] Values { get; set => SetProperty(ref field, value); } = [];
    }
}
