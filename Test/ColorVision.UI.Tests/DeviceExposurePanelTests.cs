using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Themes;
using Newtonsoft.Json.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class DeviceExposurePanelTests
{
    [Fact]
    public void AveragingCountsStartAtOneAndCannotRestoreANonpositiveValue()
    {
        Assert.Equal(1, new DisplayCameraConfig().AvgCount);
        Assert.Equal(1, new DisplaySpectrumConfig().AveNum);
        var camera = JObject.Parse("""{"AvgCount":0}""").ToObject<DisplayCameraConfig>()!;
        var spectrum = JObject.Parse("""{"AveNum":-2,"MaxAveNum":0}""").ToObject<DisplaySpectrumConfig>()!;
        Assert.Equal((1, 1, 1), (camera.AvgCount, spectrum.AveNum, spectrum.MaxAveNum));
        camera.AvgCount = spectrum.AveNum = 4;
        Assert.Equal((4, 4), (camera.AvgCount, spectrum.AveNum));
    }

    [Fact]
    public Task SpectrumCardDisplaysCalculatedTimesBeyondTheManualRangeAndKeepsTheMeasurementSwitch() => WpfTestHost.Invoke(async () =>
    {
        var previous = ConfigService.Instance;
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var dictionary in theme) resources.Add(dictionary);
            using var device = new DeviceSpectrum(new() { Id = -3, Code = "panel-spectrum", Value = "{}" });
            device.SpectrumBackend.SetLocalStatus(DeviceStatusType.Opened);
            using var card = new DisplaySpectrum(device);
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            Assert.True(device.CalculateIntegrationTimeCommand.CanExecute(null));
            Assert.Equal(1, card.SpectrumSliderAveNum.Minimum);
            var average = InputFor(card.SpectrumSliderAveNum);
            Enter(average, "0");
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.Equal("1", average.Text);
            Assert.Equal(1, device.DisplayConfig.AveNum);

            var time = InputFor(card.SpectrumSliderIntTime);
            device.DisplayConfig.IntTime = 12500.25;
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.Equal("12500.25", time.Text);
            Enter(time, "9001");
            Assert.Equal(device.DisplayConfig.MaxIntTime, device.DisplayConfig.IntTime);

            card.Measure(new Size(300, double.PositiveInfinity));
            card.Arrange(new Rect(0, 0, 300, card.DesiredSize.Height));
            card.UpdateLayout();
            AssertAligned(average, time);
            AssertAligned(card.SpectrumSliderAveNum, card.SpectrumSliderIntTime);

            void AssertAligned(FrameworkElement top, FrameworkElement bottom)
            {
                Assert.True(top.ActualWidth > 0);
                Assert.Equal(top.ActualWidth, bottom.ActualWidth);
                Assert.Equal(top.TranslatePoint(default, card).X, bottom.TranslatePoint(default, card).X);
            }

            device.DisplayConfig.IsAutoIntTime = true;
            device.SpectrumBackend.SetLocalStatus(DeviceStatusType.Closed);
            device.DisplayConfig.UseLocalSpectrum = false;
            device.DService.DeviceStatus = DeviceStatusType.Opened;
            Assert.False(device.CalculateIntegrationTimeCommand.CanExecute(null));
            Assert.True(device.DisplayConfig.IsAutoIntTime);
        }
        finally
        {
            foreach (var dictionary in theme) resources.Remove(dictionary);
            TestEnvironment.SetConfig(previous);
        }

        static TextBox InputFor(FrameworkElement slider) => ((Panel)slider.Parent).Children.OfType<TextBox>()
            .Single(input => Grid.GetRow(input) == Grid.GetRow(slider));

        static void Enter(TextBox input, string text)
        {
            input.SetCurrentValue(TextBox.TextProperty, text);
            input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        }
    });
}
