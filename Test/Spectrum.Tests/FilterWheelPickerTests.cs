using ColorVision.UI.Tests;
using Newtonsoft.Json;
using Spectrum.Configs;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Spectrum.Tests;

public sealed class FilterWheelPickerTests
{
    [Fact]
    public void ComboBoxAndOptionalDialUseTheSameMappedHoleNumbers() => WpfTestHost.Invoke(() =>
    {
        var config = new FilterWheelConfig { Ports = FilterWheelPorts.Six };
        var picker = new FilterWheelPicker
        {
            DataContext = new { FilterWheelConfig = config },
            Positions = config.MappedPositions,
            CurrentPosition = 0
        };
        Layout(picker);
        var combo = Assert.Single(Descendants(picker).OfType<ComboBox>());
        var toggle = Assert.Single(Descendants(picker).OfType<CheckBox>());
        Assert.False(toggle.IsChecked);
        Assert.Equal(5, combo.Items.Count);
        double compactHeight = picker.ActualHeight;

        config.HoleMapping.RemoveAt(1);
        picker.Positions = config.MappedPositions;
        combo.SelectedIndex = 1;
        Assert.Equal(2, picker.TargetPosition);
        toggle.IsChecked = true;
        Layout(picker);
        Assert.True(picker.ActualHeight > compactHeight);
        Assert.True(JsonConvert.DeserializeObject<FilterWheelConfig>(JsonConvert.SerializeObject(config))!.ShowWheelAnimation);
        var lens = Assert.Single(Descendants(picker).OfType<Button>(), b => AutomationProperties.GetName(b) == "4: Empty");
        lens.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        toggle.IsChecked = false;
        Layout(picker);
        Assert.Equal(compactHeight, picker.ActualHeight);
        Assert.Equal(4, combo.SelectedValue);
        Assert.Equal(0, picker.CurrentPosition);
    });

    [Theory]
    [InlineData(FilterWheelPorts.Five)]
    [InlineData(FilterWheelPorts.Six)]
    [InlineData(FilterWheelPorts.Twelve)]
    public void LensClickSelectsTargetButOnlyReadbackMovesItToTheTop(FilterWheelPorts ports) => WpfTestHost.Invoke(() =>
    {
        var config = new FilterWheelConfig { Ports = ports, ShowWheelAnimation = true };
        var picker = new FilterWheelPicker { DataContext = new { FilterWheelConfig = config }, Positions = config.Positions, CurrentPosition = 0 };
        Layout(picker);

        var lenses = Descendants(picker).OfType<Button>().Where(b => !string.IsNullOrEmpty(AutomationProperties.GetName(b))).ToArray();
        Assert.Equal(config.Positions.Select(p => p.Value), lenses.Select(AutomationProperties.GetName));
        for (int i = 0; i < lenses.Length; i++)
            Assert.Contains(Descendants(lenses[i]).OfType<TextBlock>(), t => t.Text == i.ToString());

        Point Center(Button b) => b.TranslatePoint(new Point(b.ActualWidth / 2, b.ActualHeight / 2), picker);
        Button? TopLens() => lenses.MinBy(b => Center(b).Y);
        double diameter = (Center(lenses[0]) - lenses[0].TranslatePoint(new Point(0, lenses[0].ActualHeight / 2), picker)).Length * 2;
        Assert.True(diameter > 0);
        Assert.All(lenses.Skip(1), b => Assert.True((Center(b) - Center(lenses[0])).Length >= diameter));
        int target = ports == FilterWheelPorts.Twelve ? 11 : 2;
        lenses[target].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(target, picker.TargetPosition);
        Assert.Same(lenses[0], TopLens());
        var start = Center(lenses[target]);
        picker.MovingTo = target;
        Point pending = Center(lenses[target]);
        Assert.NotEqual(start, pending);
        Assert.Equal(0, picker.CurrentPosition);
        picker.CurrentPosition = target;
        picker.MovingTo = -1;
        Assert.True(Center(lenses[target]).Y < pending.Y);
        Assert.Same(lenses[target], TopLens());
        picker.CurrentPosition = -1;
        Assert.Equal(-1, picker.TargetPosition);
    });

    private static void Layout(FrameworkElement picker)
    {
        picker.Measure(new Size(300, double.PositiveInfinity));
        picker.Arrange(new Rect(picker.DesiredSize));
        picker.UpdateLayout();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
