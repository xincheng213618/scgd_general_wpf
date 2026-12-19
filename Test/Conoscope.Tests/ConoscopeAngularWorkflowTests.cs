using Conoscope.ApplicationServices.Analysis;
using Conoscope.Core;
using Conoscope.Presentation;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Point = System.Windows.Point;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeAngularWorkflowTests
{
    [Fact]
    public Task OptionsDialogDefaultsOffValidatesInputsAndKeepsAnUncommittedDraft()
    {
        return ConoscopeTestWorkspace.Run(() =>
        {
            ConoscopeExportContext source = new()
            {
                ModelName = "VA60", ImageWidth = 121, ImageHeight = 121, Center = new Point(60, 60),
                MaxAngle = 60, PixelsPerDegree = 1, ReadXyz = (_, _) => new(0, 100, 0)
            };
            var dialog = new ConoscopeAngularAnalysisWindow(source);
            try
            {
                Assert.True(dialog.TryGetOptions(out var initial, out _));
                Assert.Equal(ConoscopeAngularQuantity.Luminance, initial.Quantity);
                Assert.Equal(ConoscopeMirrorDirection.None, initial.MirrorDirection);
                ((TextBox)dialog.FindName("EmitterSize")).Text = "0";
                Assert.True(dialog.TryGetOptions(out _, out _));
                ((RadioButton)dialog.FindName("IntensityOption")).IsChecked = true;
                Assert.False(dialog.TryGetOptions(out _, out _));
                Assert.False(((Button)dialog.FindName("GenerateButton")).IsEnabled);
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
                ((TextBox)dialog.FindName("EmitterSize")).Text = "0,5";
                ((ComboBox)dialog.FindName("SizeMode")).SelectedIndex = 1;
                Assert.True(dialog.TryGetOptions(out var intensity, out _));
                Assert.Equal(0.5e-6, intensity.AreaSquareMeters);
                ((CheckBox)dialog.FindName("MirrorEnabled")).IsChecked = true;
                for (int direction = 0; direction < 4; direction++)
                {
                    ((ComboBox)dialog.FindName("MirrorDirection")).SelectedIndex = direction;
                    Assert.True(dialog.TryGetOptions(out var mirrored, out _));
                    Assert.Equal((ConoscopeMirrorDirection)(direction + 1), mirrored.MirrorDirection);
                    Assert.Equal(ConoscopeAngularAnalysisOptions.DefaultRegion(mirrored.MirrorDirection, 60), mirrored.MirrorRegion);
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)dialog.FindName("TargetRectangle")).Visibility);
                }
                ((TextBox)dialog.FindName("MaxX")).Text = "10"; // Right -> left must not cross into the reference half.
                Assert.False(dialog.TryGetOptions(out _, out _));
                dialog.SelectRegion(new Point(-20, 10), new Point(-5, -30));
                Assert.True(dialog.TryGetOptions(out var rectangle, out _));
                Assert.Equal(new ConoscopeAngularRegion(-20, -5, -30, 10), rectangle.MirrorRegion);
                var targetRectangle = (FrameworkElement)dialog.FindName("TargetRectangle");
                Assert.Equal(120, Canvas.GetLeft(targetRectangle));
                Assert.Equal(150, Canvas.GetTop(targetRectangle));
                Assert.Equal(45, targetRectangle.Width);
                Assert.Equal(120, targetRectangle.Height);
                dialog.SelectRegion(new Point(-20, 10), new Point(100, -100));
                Assert.True(dialog.TryGetOptions(out var clamped, out _));
                Assert.Equal(new ConoscopeAngularRegion(-20, 0, -60, 10), clamped.MirrorRegion);
                ((CheckBox)dialog.FindName("MirrorEnabled")).IsChecked = false;
                Assert.True(dialog.TryGetOptions(out _, out _));
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)dialog.FindName("TargetRectangle")).Visibility);
                Assert.Equal(new ConoscopeAngularAnalysisOptions(), dialog.Options);
            }
            finally { dialog.Close(); }
        });
    }
}
