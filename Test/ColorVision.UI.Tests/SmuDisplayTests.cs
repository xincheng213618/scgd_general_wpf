using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Themes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class SmuDisplayTests
{
    [Fact]
    public Task ManualOptionsFollowTheOpenConnection() => WpfTestHost.Invoke(async () =>
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryDark.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var window = new Window { ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 360, Height = 360 };
        try
        {
            foreach (var dictionary in theme) resources.Add(dictionary);
            using var device = new DeviceSMU(new() { Id = -3, Code = "display-smu", Name = "DEV.SMU.Default", Value = "{}" });
            device.DisplayConfig.UseLocalSmu = false;
            var card = new DisplaySMU(device) { VerticalAlignment = VerticalAlignment.Top };
            window.Content = card;
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var source = ViewHelper.FindVisualChild<RadioButton>(card);

            async Task Check(DeviceStatusType status, bool visible, bool enabled = false)
            {
                device.DService.DeviceStatus = status;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(card.ButtonSourceMeter1.IsVisible);
                Assert.True(card.ConfigureButton.IsVisible);
                Assert.Equal(visible, card.CbChannel.IsVisible);
                Assert.Equal(visible, source.IsVisible);
                if (visible)
                {
                    Assert.Equal(enabled, card.CbChannel.IsEnabled);
                    Assert.Equal(enabled, source.IsEnabled);
                }
            }

            await Check(DeviceStatusType.UnInit, false);
            await Check(DeviceStatusType.Opening, false);
            await Check(DeviceStatusType.Opened, true, true);
            await Check(DeviceStatusType.LiveOpened, true, true);
            await Check(DeviceStatusType.Busy, true);
            await Check(DeviceStatusType.Free, true, true);
            await Check(DeviceStatusType.Closing, false);
            await Check(DeviceStatusType.Closed, false);

            var open = card.ButtonSourceMeter1;
            var bounds = open.TransformToVisual(card.DisPlayBorder).TransformBounds(new Rect(open.RenderSize));
            Assert.Equal(bounds.Top, card.DisPlayBorder.ActualHeight - bounds.Bottom, tolerance: 1);
        }
        finally
        {
            window.Close();
            foreach (var dictionary in theme) resources.Remove(dictionary);
        }
    });
}
