using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Calibration;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Tests;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class SpectrumCalibrationGroupWindowTests
{
    [Fact]
    public Task BoundWheelOpenFailureOptionDefaultsOnAndKeepsTheSavedChoiceWithoutAutoSwitching() => WpfTestHost.Invoke(async () =>
    {
        var original = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigSpectrum>(
            """{"NDConfig":{"NDBindDeviceCode":"TEST-ND","IsNDPort":false}}""");
        var draft = new SpectrumConfigurationDraft(original);
        var previousConfig = ConfigService.Instance;
        var previousResources = SysResourceDao.Instance;
        var theme = new ThemeResourceDictionary();
        var resources = Application.Current.Resources.MergedDictionaries;
        SpectrumCalibrationGroupWindow? window = null;
        try
        {
            ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
            // Keep the device picker off the workstation's local database.
            SysResourceDao.Instance = new(isConnected: () => true);
            resources.Add(theme);
            window = new(draft.Config, opensLocally: true);
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            Assert.Equal(Visibility.Visible, window.LocalNdOptions.Visibility);
            Assert.False(window.LocalNdEnabled.IsChecked);
            Assert.True(window.IgnoreNdOpenFailure.IsEnabled);
            Assert.True(window.IgnoreNdOpenFailure.IsChecked);
            var body = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
            body.Measure(new Size(766, 532));
            body.Arrange(new Rect(0, 0, 766, 532));
            Assert.Equal(window.LocalNdEnabled.TranslatePoint(default, body).Y, window.IgnoreNdOpenFailure.TranslatePoint(default, body).Y);
            window.IgnoreNdOpenFailure.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            Assert.True(draft.Config.NDConfig.IgnoreBoundWheelOpenFailure);
            Assert.True(window.TrySaveChanges(out string error), error);
            window.Close();
            Assert.False(draft.Config.NDConfig.IgnoreBoundWheelOpenFailure);
            Assert.True(original.NDConfig.IgnoreBoundWheelOpenFailure);
            Assert.True(draft.TryApply(original, out error), error);

            window = new(original, opensLocally: true);
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            Assert.False(window.IgnoreNdOpenFailure.IsChecked);
            Assert.False(window.LocalNdEnabled.IsChecked);
            window.IgnoreNdOpenFailure.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            Assert.True(window.TrySaveChanges(out error), error);
            Assert.True(original.NDConfig.IgnoreBoundWheelOpenFailure);
            window.Close();
            window = new(original, opensLocally: false);
            Assert.Equal(Visibility.Collapsed, window.LocalNdOptions.Visibility);
        }
        finally
        {
            window?.Close();
            resources.Remove(theme);
            SysResourceDao.Instance = previousResources;
            ConfigService.SetInstance(previousConfig);
        }
    });
}
