using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Themes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class DevicePropertyWindowTests
{
    [Fact]
    public void PropertiesOpensTheEditorDirectlyWhenItIsTheOnlyCard() => WpfTestHost.Invoke(() =>
    {
        using var device = new DeviceService<DeviceServiceConfig>(new() { Code = "edit-only", Name = "Sensor", Value = "{}" });
        bool opened = false;
        device.EditCommand = new RelayCommand(_ => opened = true);

        device.PropertyCommand.Execute(null);

        Assert.True(opened);
    });

    [Fact]
    public Task CameraEditCardPrecedesTheOtherCardsAndOnlyDeleteStaysInTheHeader() => WpfTestHost.Invoke(async () =>
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            foreach (var dictionary in theme) resources.Add(dictionary);
            using var camera = new DeviceCamera(new() { Id = -2, Code = "camera-actions", Name = "Camera", Value = "{}" });
            var window = new DevicePropertyWindow(camera);
            try
            {
                var root = (FrameworkElement)window.Content;
                // WPF switches to manual sizing when the user drags the window border.
                window.SizeToContent = SizeToContent.Manual;
                foreach (var (width, columns) in new[] { (560d, 2), (window.MinWidth, 1), (560d, 2) })
                {
                    var size = new Size(width, 600);
                    root.Measure(size);
                    root.Arrange(new Rect(size));
                    await Dispatcher.Yield(DispatcherPriority.Loaded);
                    root.UpdateLayout();

                    var buttons = Buttons(root).ToArray();
                    Button Find(ICommand command) => Assert.Single(buttons, button => button.Command == command);
                    var edit = Find(camera.EditCommand);
                    var delete = Find(camera.DeleteCommand);
                    var cards = new[] { Find(camera.OpenPhyCameraMangerCommand), Find(camera.EditPhyCameraConfigCommand),
                        Find(camera.ReleaseLocalCalibrationCacheCommand), Find(camera.UserCalibrationCommand) };
                    var positions = cards.Select(card => card.TranslatePoint(new Point(), root)).ToArray();
                    Assert.True(delete.TranslatePoint(new Point(), root).Y < edit.TranslatePoint(new Point(), root).Y);
                    Assert.True(edit.TranslatePoint(new Point(), root).Y < positions.Min(point => point.Y));
                    Assert.True(edit.ActualWidth >= columns * cards.Min(card => card.ActualWidth));
                    Assert.Equal(columns, positions.Select(point => point.X).Distinct().Count());
                    Assert.Equal(4 / columns, positions.Select(point => point.Y).Distinct().Count());
                }
            }
            finally { window.Close(); }
        }
        finally
        {
            foreach (var dictionary in theme) resources.Remove(dictionary);
        }
    });

    private static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button button) yield return button;
            else foreach (var descendant in Buttons(child)) yield return descendant;
        }
    }
}
