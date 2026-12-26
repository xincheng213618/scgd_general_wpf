using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Themes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class DisplayCardMenuTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CardMenuKeepsDeviceActionsInTheWindowUntilDismissed(bool dark) => WpfTestHost.Invoke(async () =>
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = (dark ? ThemeManager.ResourceDictionaryDark : ThemeManager.ResourceDictionaryWhite).Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var window = new Window { ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 560, Height = 360 };
        var controls = DisPlayManager.GetInstance().IDisPlayControls;
        var previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var dictionary in theme) resources.Add(dictionary);
            using var device = new DeviceSpectrum(new() { Id = -3, Code = "menu-spectrum", Name = "光谱仪", Value = "{}" });
            using var card = new DisplaySpectrum(device) { Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
            controls.Add(card);
            try
            {
                var root = new Grid { Children = { card } };
                root.SetResourceReference(Panel.BackgroundProperty, "CV.Surface.WorkspaceChrome");
                window.Content = root;
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var more = ViewHelper.FindVisualChild<DisplayPinButton>(card);
                var layer = AdornerLayer.GetAdornerLayer(root);
                var commands = card.ContextMenu.Items.OfType<MenuItem>().Select(item => item.Command).ToArray();
                Assert.Contains(device.PropertyCommand, commands);
                Assert.Contains(device.OpenCalibrationGroupWindowCommand, commands);
                Assert.DoesNotContain(device.RefreshCommand, commands);

                async Task<Button[]> Open()
                {
                    ((IToggleProvider)new ToggleButtonAutomationPeer(more)).Toggle();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var overlay = Assert.Single(layer.GetAdorners(root));
                    Assert.Same(PresentationSource.FromVisual(card), PresentationSource.FromVisual(overlay));
                    Assert.False(card.ContextMenu.IsOpen);
                    var buttons = ViewHelper.FindVisualChild<ItemsControl>(overlay).Items.OfType<Button>().ToArray();
                    Assert.Equal(commands, buttons.Skip(1).Select(button => button.Command));
                    double widest = buttons.Max(button => button.DesiredSize.Width);
                    Assert.All(buttons, button =>
                    {
                        Assert.True(button.ActualHeight > 0);
                        Assert.Equal(widest, button.ActualWidth, tolerance: 1);
                        var bounds = button.TransformToVisual(root).TransformBounds(new Rect(button.RenderSize));
                        Assert.True(new Rect(root.RenderSize).Contains(bounds));
                    });
                    return buttons;
                }

                var first = (await Open())[0];
                var center = first.TranslatePoint(new Point(first.ActualWidth / 2, first.ActualHeight / 2), window);
                Assert.Same(first, ViewHelper.HitTestView<Button>(window, center));
                Assert.False(DisPlayManager.IsPinned(card));
                ((IInvokeProvider)new ButtonAutomationPeer(first)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(DisPlayManager.IsPinned(card));
                Assert.False(more.IsChecked);
                card.HorizontalAlignment = HorizontalAlignment.Right;
                card.VerticalAlignment = VerticalAlignment.Bottom;
                root.UpdateLayout();
                Assert.NotEqual(first.Content, (await Open())[0].Content);
                window.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
                Assert.False(more.IsChecked);
                Assert.Null(layer.GetAdorners(root));
                await Open();
                window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Assert.Null(layer.GetAdorners(root));
                ((IInvokeProvider)new ButtonAutomationPeer((await Open())[0])).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(DisPlayManager.IsPinned(card));
            }
            finally { controls.Remove(card); }
        }
        finally
        {
            window.Close();
            foreach (var dictionary in theme) resources.Remove(dictionary);
            TestEnvironment.SetConfig(previous);
        }
    });
}
