using ColorVision.Engine.Templates.POI;
using Conoscope.Analysis;
using Conoscope.ApplicationServices.Analysis;
using Conoscope.Presentation.Ribbon;
using System.Windows;
using System.Windows.Controls;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeCapturePanelTests
{
    [Fact]
    public Task CapturesSurviveTabChangesUntilExplicitlyClearedAndFailuresRetainThePreviousSource() =>
        ConoscopeTestWorkspace.WithImage(first =>
        {
            var panel = new ConoscopeCapturePanel();
            Assert.Equal("sRGB", Assert.IsType<ColorGamutStandard>(panel.GamutStandard.SelectedItem).Name, ignoreCase: true);
            Assert.False(panel.btnRecordGamutRed.IsEnabled);
            Assert.False(panel.btnComputeGamut.IsEnabled);
            Assert.False(panel.btnComputeContrast.IsEnabled);
            var prompt = panel.btnRecordGamutRed.ToolTip;

            using var active = new ConoscopeRibbonState(first);
            panel.DataContext = active;
            ConoscopeTestWorkspace.SetDocumentProperty(first, nameof(ConoscopeDocument.FileName), "first.cvraw");
            first.RefreshRenderingFromConfig();
            Assert.False(panel.btnRecordGamutRed.IsEnabled);
            first.ImageView.ReplaceFocusCirclesFromPoiPoints([At(90)]);
            Assert.True(active.CanRecordFocus);
            panel.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Same(active, panel.btnRecordGamutRed.DataContext);
            Assert.True(panel.btnRecordGamutRed.IsEnabled);
            Click(panel.btnRecordGamutRed);
            Click(panel.btnRecordContrastWhite);
            Assert.Contains("first.cvraw", panel.btnRecordGamutRed.ToolTip.ToString());
            Assert.Equal(DependencyProperty.UnsetValue, panel.btnRecordGamutRed.ReadLocalValue(Control.ForegroundProperty));
            Assert.True(panel.btnClearGamut.IsEnabled);
            Assert.True(panel.btnClearContrast.IsEnabled);
            Assert.False(panel.btnComputeGamut.IsEnabled);
            Assert.False(panel.btnComputeContrast.IsEnabled);

            active.Dispose();
            Assert.False(panel.btnRecordGamutGreen.IsEnabled);
            Assert.False(panel.TryRecord(CaptureSlot.GamutRed, out var detached));
            Assert.Contains("first.cvraw", detached);
            first.Dispose();

            using (var second = new ConoscopeView())
            using (var attached = new ConoscopeRibbonState(second))
            {
                panel.DataContext = attached;
                ConoscopeTestWorkspace.SetDocumentProperty(second, nameof(ConoscopeDocument.FileName), "second.cvraw");
                foreach (var plane in new[] { "X", "Y", "Z" })
                    ConoscopeTestWorkspace.SetDocumentProperty(second, plane,
                        new OpenCvSharp.Mat(240, 240, OpenCvSharp.MatType.CV_32FC1, OpenCvSharp.Scalar.All(3)));
                second.RefreshRenderingFromConfig();
                second.ImageView.ReplaceFocusCirclesFromPoiPoints([At(60), At(150)]);
                Assert.False(panel.TryRecord(CaptureSlot.GamutRed, out var duplicate));
                Assert.Contains("first.cvraw", duplicate);
                Assert.Contains("first.cvraw", panel.btnRecordGamutRed.ToolTip.ToString());

                second.ImageView.ReplaceFocusCirclesFromPoiPoints([At(60)]);
                Click(panel.btnRecordGamutGreen);
                Click(panel.btnRecordGamutBlue);
                Click(panel.btnRecordContrastBlack);
                Assert.Contains("second.cvraw", panel.btnRecordContrastBlack.ToolTip.ToString());
                second.ImageView.ClearFocusCircles();
                Assert.False(panel.btnRecordContrastBlack.IsEnabled);
                panel.DataContext = null;
            }

            Assert.False(panel.btnRecordGamutRed.IsEnabled);
            Assert.True(panel.btnComputeGamut.IsEnabled);
            Assert.True(panel.btnComputeContrast.IsEnabled);
            panel.GamutStandard.SelectedIndex = -1;
            Assert.False(panel.btnComputeGamut.IsEnabled);
            panel.GamutStandard.SelectedIndex = 1;
            Assert.True(panel.btnComputeGamut.IsEnabled);

            var anotherWorkspace = new ConoscopeCapturePanel();
            Assert.False(anotherWorkspace.btnClearGamut.IsEnabled);
            Assert.False(anotherWorkspace.btnClearContrast.IsEnabled);
            Click(panel.btnClearGamut);
            Assert.Equal(prompt, panel.btnRecordGamutRed.ToolTip);
            Assert.False(panel.btnComputeGamut.IsEnabled);
            Assert.True(panel.btnComputeContrast.IsEnabled);
            Click(panel.btnClearContrast);
            Assert.False(panel.btnComputeContrast.IsEnabled);
            Assert.False(panel.btnClearContrast.IsEnabled);
        });

    private static PoiPoint At(int x) => new(1, x, "center", PoiShape.Circle, x, 120, 12, 12);

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
