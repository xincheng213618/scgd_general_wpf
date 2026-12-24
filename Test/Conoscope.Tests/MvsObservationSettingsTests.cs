using Conoscope.MVS;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class MvsObservationSettingsTests
{
    [Fact]
    public void InvalidAndRoundedToZeroDiametersCannotBecomePresets()
    {
        MVSViewWindowConfig config = new();
        foreach (double value in new[] { 0d, -1d, double.NaN, double.PositiveInfinity, 0.00001 })
            Assert.False(config.TryAddGratingDiameter(value));

        Assert.Equal(3, config.SelectedGratingDiameterMillimeters);
        config.GratingDiametersMillimeters = [double.PositiveInfinity, 0.00001, 1.2499999, 1.25, double.NaN];
        Assert.Equal(1.25, Assert.Single(config.GratingDiametersMillimeters));
        Assert.Equal(1.25, config.SelectedGratingDiameterMillimeters);
    }

    [Fact]
    public void RemovingOneOfTwoAdjacentSizesKeepsTheOtherAndAllowsAnEmptyOverlay()
    {
        MVSViewWindowConfig config = new() { GratingDiametersMillimeters = [1, 1.0001] };
        Assert.True(config.RemoveGratingDiameter(1));
        Assert.Equal(1.0001, Assert.Single(config.GratingDiametersMillimeters));
        Assert.Equal(1.0001, config.SelectedGratingDiameterMillimeters);
        Assert.True(config.RemoveGratingDiameter(1.0001));
        Assert.Equal(0, config.SelectedGratingDiameterMillimeters);
        Assert.True(config.TryAddGratingDiameter(2.5));
        Assert.Equal(2.5, config.SelectedGratingDiameterMillimeters);
    }

    [Fact]
    public Task AddingOrReselectingASizeUsesTheSameListAndRejectsInvalidCalibration() => ConoscopeTestWorkspace.Run(() =>
    {
        var manager = MVSViewManager.GetInstance();
        var savedConfig = manager.Config;
        manager.Config = new MVSViewWindowConfig();
        var dialog = new MVSGratingSettingsWindow(manager);
        try
        {
            void ApplyBindings() => dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            ApplyBindings();

            void Add(string text)
            {
                dialog.NewDiameter.Text = text;
                dialog.AddDiameter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ApplyBindings();
            }

            Add("1.25");
            Assert.Equal(1.25, dialog.DiameterList.SelectedItem);
            Assert.Equal(new[] { 3d, 2d, 1.25, 1d, 0.5 }, manager.Config.GratingDiametersMillimeters);
            Add("2");
            Assert.Equal(2d, dialog.DiameterList.SelectedItem);
            Add("NaN");
            Assert.Equal(Visibility.Visible, dialog.DiameterError.Visibility);
            Assert.Equal(5, dialog.DiameterList.Items.Count);
            Assert.Equal(2, manager.Config.SelectedGratingDiameterMillimeters);

            void CommitScale(string text)
            {
                dialog.ScaleInput.SetCurrentValue(TextBox.TextProperty, text);
                dialog.ScaleInput.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, dialog.ScaleInput, dialog.CenterXInput)
                {
                    RoutedEvent = Keyboard.LostKeyboardFocusEvent
                });
                ApplyBindings();
            }

            CommitScale("0.03125");
            Assert.Equal(0.03125, manager.CurrentModelProfile.ObservationCameraScaleCoefficient);
            CommitScale("NaN");
            Assert.Equal(0.03125, manager.CurrentModelProfile.ObservationCameraScaleCoefficient);
            Assert.Equal("0.03125", dialog.ScaleInput.Text);
        }
        finally
        {
            dialog.Close();
            manager.Config = savedConfig;
        }
    });
}
