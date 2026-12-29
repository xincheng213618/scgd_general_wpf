using ColorVision.UI.Tests;
using Newtonsoft.Json;
using Spectrum.Configs;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Spectrum.Tests;

public sealed class FilterWheelPickerTests
{
    [Fact]
    public Task ComboBoxAndOptionalDialUseTheSameMappedHoleNumbers() => WpfTestHost.Invoke(async () =>
    {
        var config = new FilterWheelConfig { Ports = FilterWheelPorts.Six };
        var picker = new FilterWheelPicker
        {
            DataContext = new { FilterWheelConfig = config },
            Positions = config.MappedPositions,
            CurrentPosition = 0
        };
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        Assert.False(config.ShowWheelAnimation);
        config.HoleMapping.RemoveAt(1);
        picker.Positions = config.MappedPositions;
        picker.Targets.SelectedIndex = 1;
        Assert.Equal(2, picker.TargetPosition);

        picker.Animate.SetCurrentValue(CheckBox.IsCheckedProperty, true);
        Assert.True(JsonConvert.DeserializeObject<FilterWheelConfig>(JsonConvert.SerializeObject(config))!.ShowWheelAnimation);
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        SelectHole(picker, 4);
        picker.Animate.SetCurrentValue(CheckBox.IsCheckedProperty, false);
        Assert.False(config.ShowWheelAnimation);
        Assert.Equal(4, picker.TargetPosition);
        Assert.Equal(0, picker.CurrentPosition);
    });

    [Theory]
    [InlineData(FilterWheelPorts.Five)]
    [InlineData(FilterWheelPorts.Six)]
    [InlineData(FilterWheelPorts.Twelve)]
    public void SelectingAHoleDoesNotChangeTheConfirmedPositionBeforeReadback(FilterWheelPorts ports) => WpfTestHost.Invoke(() =>
    {
        var config = new FilterWheelConfig { Ports = ports, ShowWheelAnimation = true };
        var picker = new FilterWheelPicker { DataContext = new { FilterWheelConfig = config }, Positions = config.Positions, CurrentPosition = 0 };
        int target = (int)ports - 1;
        SelectHole(picker, target);
        Assert.Equal(target, picker.TargetPosition);
        Assert.Equal(0, picker.CurrentPosition);
        picker.MovingTo = target;
        Assert.Equal(0, picker.CurrentPosition);

        // A readback from an earlier move must not overwrite the user's newer selection.
        SelectHole(picker, 1);
        picker.CurrentPosition = target;
        picker.MovingTo = -1;
        Assert.Equal(1, picker.TargetPosition);
        picker.CurrentPosition = 1;
        picker.CurrentPosition = -1;
        Assert.Equal(-1, picker.TargetPosition);
    });

    private static void SelectHole(FilterWheelPicker picker, int position)
    {
        string label = picker.Positions!.Single(entry => entry.Key == position).Value;
        var lens = Assert.Single(Descendants(picker).OfType<Button>(), button => AutomationProperties.GetName(button) == label);
        lens.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
