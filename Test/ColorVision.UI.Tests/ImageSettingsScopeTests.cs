using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Ruler;
using ColorVision.ImageEditor.EditorTools.Filters;
using ColorVision.ImageEditor.Settings;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.UI.Tests;

public sealed class ImageSettingsScopeTests
{
    [Fact]
    public void CalibrationIsSharedInsideOneViewButIsolatedAcrossViews() => Run(service =>
    {
        using ImageView first = new();
        using ImageView second = new();
        first.Config.SetViewState(ImageCalibrationService.CalibrationSourceKeyProperty, "camera-a");
        second.Config.SetViewState(ImageCalibrationService.CalibrationSourceKeyProperty, "camera-b");
        ImageCalibrationService.ApplyToView(first.Config);
        ImageCalibrationService.ApplyToView(second.Config);
        Assert.Single(ImageCalibrationConfig.Instance.Profiles); // Reading an unknown source does not create a saved profile.
        DrawingVisualScaleHost scale = new(first.Config) { ActualLength = 0.2, PhysicalUnit = "mm", IsUsePhysicalUnit = true };
        DrawingVisualRuler ruler = new();
        first.EditorContext.DrawCanvas.AddVisual(ruler);
        Assert.Same(first.Config.Calibration, ruler.Calibration);
        Assert.Equal(0.2, ruler.EffectiveActualLength);
        Assert.Equal("mm", ruler.EffectivePhysicalUnit);
        Assert.Throws<ArgumentException>(() => second.EditorContext.DrawCanvas.AddVisual(ruler));
        Assert.Same(first.Config.Calibration, ruler.Calibration);
        Assert.Equal(1, second.Config.Calibration.ActualLength);
        Assert.False(second.Config.Calibration.IsUsePhysicalUnit);
        Assert.Empty(service.SavedTypes);
        ImageCalibrationService.SaveCurrent(first.Config);
        Assert.Equal(0.2, ImageCalibrationConfig.Instance.ReadProfile("camera-a").ActualLength);
        Assert.Equal(1, ImageCalibrationConfig.Instance.ReadProfile("camera-b").ActualLength);
        Assert.Equal(new[] { typeof(ImageCalibrationConfig) }, service.SavedTypes);
        GC.KeepAlive(scale);
    });

    [Fact]
    public void CalibrationReloadAndSourceSwitchAreExplicit() => Run(_ =>
    {
        using ImageView view = new();
        view.Config.Calibration.ActualLength = 0.1;
        ImageCalibrationService.ApplyToView(view.Config);
        Assert.Equal(0.1, view.Config.Calibration.ActualLength);
        ImageCalibrationService.ApplyToView(view.Config, reload: true);
        Assert.Equal(1, view.Config.Calibration.ActualLength);
        view.Config.Calibration.ActualLength = 0.2;
        view.Config.SetImageMetadata(ImageViewPropertyKeys.CameraModel, "camera");
        ImageCalibrationService.ApplyToView(view.Config);
        Assert.Equal(1, view.Config.Calibration.ActualLength);
        Assert.StartsWith("Camera:", view.Config.CalibrationProfileKey);
    });

    [Fact]
    public void SessionSavesOnlyChangedPersistentTargetsAndRetriesOnlyFailures() => Run(_ =>
    {
        DisplayShaderFilterState first = new(), second = new(), current = new();
        int firstSaves = 0, secondSaves = 0, legacySaves = 0;
        bool fail = true;
        using ImageSettingsSession session = new(new[] {
            new ImageViewSettingsEntry("a", "a", first, () => firstSaves++) { Scope = ImageSettingsScope.Defaults },
            new ImageViewSettingsEntry("b", "b", second, () => { if (fail) throw new IOException("disk unavailable"); secondSaves++; }) { Scope = ImageSettingsScope.Application },
            new ImageViewSettingsEntry("legacy", "legacy", current, () => legacySaves++)
        });
        current.Brightness = 0.5;
        Assert.False(session.HasChanges);
        first.Brightness = 0.2;
        first.Brightness = 0;
        Assert.False(session.HasChanges);
        first.Brightness = second.Brightness = 0.3;
        Assert.Single(session.SaveChanged());
        Assert.Equal(1, firstSaves);
        Assert.True(session.HasChanges);
        fail = false;
        Assert.Empty(session.SaveChanged());
        Assert.False(session.HasChanges);
        Assert.Equal(1, firstSaves);
        Assert.Equal(1, secondSaves);
        Assert.Equal(0, legacySaves);
    });

    [Fact]
    public void SaveFailureKeepsTheWindowOpenForRetry() => Run(service =>
    {
        using ImageView view = new();
        ImageViewSettingsWindow window = new(view);
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        service.FailWrites = true;
        DisplayShaderFilterDefaultConfig.Current.State.Brightness = 0.3;
        window.Close();
        Assert.False(closed);
        Assert.Contains("disk unavailable", ((TextBlock)window.FindName("StatusText")).Text);
        service.FailWrites = false;
        window.Close();
        Assert.True(closed);
        Assert.Single(service.SavedTypes);
    });

    [Fact]
    public void SavingAReplacedConfigurationDoesNotWriteADifferentObject() => Run(service =>
    {
        var source = DisplayShaderFilterDefaultConfig.Current;
        TestEnvironment.SetConfig(new RecordingConfigService());
        Assert.Throws<InvalidOperationException>(() => ImageSettingsPersistence.Save(source));
        Assert.Empty(service.SavedTypes);
    });

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject parent)
    {
        foreach (DependencyObject child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (DependencyObject descendant in LogicalDescendants(child)) yield return descendant;
        }
    }

    private static void Run(Action<RecordingConfigService> action) => WpfTestHost.Invoke(() =>
    {
        IConfigService? previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new RecordingConfigService());
            var resources = Application.Current.Resources;
            foreach (string key in new[] { "GlobalTextBrush", "PrimaryTextBrush" }) resources[key] = Brushes.Black;
            foreach (string key in new[] { "ButtonBorderBrush", "BorderBrush", "SecondaryTextBrush" }) resources[key] = Brushes.Gray;
            foreach (string key in new[] { "GlobalBorderBrush", "GlobalBackground", "ButtonBackground" }) resources[key] = Brushes.White;
            resources["TextBox.Small"] = new Style(typeof(TextBox));
            resources["ComboBox.Small"] = new Style(typeof(ComboBox));
            resources["ButtonDefault"] = new Style(typeof(Button));
            resources["ButtonCommand"] = new Style(typeof(Button));
            resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
            resources["ToolBarImage"] = new Style(typeof(Image));
            resources["BaseStyle"] = new Style(typeof(Control));
            resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
            resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
            action((RecordingConfigService)ConfigService.Instance);
        }
        finally { TestEnvironment.SetConfig(previous!); }
    });

    private sealed class RecordingConfigService : IConfigService
    {
        private readonly ConfigHandler _defaults = new();
        public List<Type> SavedTypes { get; } = new();
        public bool FailWrites { get; set; }
        public IConfig GetRequiredService(Type type) => _defaults.GetRequiredService(type);
        public T GetRequiredService<T>() where T : IConfig => _defaults.GetRequiredService<T>();
        public void Save<T>() where T : IConfig { if (FailWrites) throw new IOException("disk unavailable"); SavedTypes.Add(typeof(T)); }
        public void SaveConfigs() { }
        public void LoadConfigs() { }
    }
}
