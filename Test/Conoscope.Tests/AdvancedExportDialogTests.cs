using Conoscope.Core;
using System.Windows;
using System.Windows.Controls;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class AdvancedExportDialogTests
{
    [Fact]
    public Task ModelAndCountsInThePreviewMatchTheJobsIncludingNearEndpointSteps() => ConoscopeSta.Run(() =>
    {
        var saved = new AdvancedExportSettings
        {
            ExportAzimuth = false, ExportPolar = true, FilePrefix = "VA", Channels = [ExportChannel.Y],
            EnableCrossSection = true, CrossSectionType = CrossSectionType.Azimuth, RadialStep = 39.999
        };
        AdvancedExportDialog dialog = new(saved);
        try
        {
            dialog.SetSource(new("VA60", new(120, 120), 60, 2));
            Assert.Contains("VA_Polar_Y_VA60_", dialog.tbExportSummary.Text);
            Assert.Equal("0–60°", dialog.tbPolarSectionRange.Text);
            Assert.Equal(2, dialog.Plan!.FileCount);
            Assert.Equal(61 * 361 + 4, dialog.Plan.SampleCount);
            dialog.chkExportPolar.IsChecked = false;
            Assert.False(dialog.txtAzimuthStep.IsEnabled);
            Assert.True(dialog.txtRadialStep.IsEnabled);
            Assert.Equal(4, dialog.Plan!.SampleCount);
            dialog.txtRadialStep.Text = "0.09";
            Assert.Null(dialog.Plan);
            Assert.False(dialog.btnExport.IsEnabled);
            dialog.txtRadialStep.Text = "0.1";
            Assert.Equal(1201, dialog.Plan!.SampleCount);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public Task PolarSectionCannotExceedTheSelectedFieldAndItsNameIncludesTheActualAngle() => ConoscopeSta.Run(() =>
    {
        var saved = new AdvancedExportSettings
        {
            ExportAzimuth = false, ExportPolar = false, EnableCrossSection = true,
            CrossSectionType = CrossSectionType.Polar, CrossSectionPolarAngle = 75.25, FilePrefix = "Test"
        };
        AdvancedExportDialog dialog = new(saved) { ExportMaxAngle = 60 };
        try
        {
            Assert.False(dialog.btnExport.IsEnabled);
            Assert.Equal("75.25", dialog.txtCrossSectionPolarAngle.Text);
            Assert.Contains("60", dialog.tbExportSummary.Text);
            dialog.ExportMaxAngle = 80;
            Assert.True(dialog.btnExport.IsEnabled);
            Assert.Contains("Test_CrossSection_Polar_75.25deg_Y_", dialog.tbExportSummary.Text);
            dialog.txtCrossSectionPolarAngle.Text = "NaN";
            Assert.False(dialog.btnExport.IsEnabled);
            dialog.txtCrossSectionPolarAngle.Text = "80";
            Assert.True(dialog.btnExport.IsEnabled);
            dialog.txtCrossSectionPolarAngle.Text = "85";
            Assert.False(dialog.btnExport.IsEnabled);
            dialog.ExportMaxAngle = 90;
            Assert.True(dialog.btnExport.IsEnabled);
            Assert.Contains("Test_CrossSection_Polar_85deg_Y_", dialog.tbExportSummary.Text);
            Assert.Equal(75.25, saved.CrossSectionPolarAngle);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public Task RestoredChannelsFollowExportOrderWithoutChangingSavedSettings() => ConoscopeSta.Run(() =>
    {
        ExportChannel[] saved = [ExportChannel.Contrast, ExportChannel.CieU, ExportChannel.Y, ExportChannel.Y];
        AdvancedExportSettings settings = new() { Channels = [.. saved], FilePrefix = "Sample" };
        AdvancedExportDialog dialog = new(settings);
        try
        {
            Assert.Equal(new[] { ExportChannel.Y, ExportChannel.CieU, ExportChannel.Contrast }, dialog.Plan!.Channels);
            Assert.Contains("Sample_Azimuth_Y_", dialog.tbExportSummary.Text);
            dialog.chkChannelY.IsChecked = false;
            Assert.Contains("Sample_Azimuth_CieU_", dialog.tbExportSummary.Text);
            dialog.chkChannelCieU.IsChecked = false;
            Assert.Contains("Sample_Azimuth_Contrast_", dialog.tbExportSummary.Text);
            dialog.chkChannelContrast.IsChecked = false;
            Assert.False(dialog.btnExport.IsEnabled);
            Assert.Equal(saved, settings.Channels);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public Task PresetsReplaceTheCurrentSelectionAndKeepTheNineChannelOrder() => ConoscopeSta.Run(() =>
    {
        AdvancedExportDialog dialog = new(new AdvancedExportSettings { Channels = [] });
        try
        {
            Assert.Equal(new[] { ExportChannel.Y }, dialog.Plan!.Channels);
            dialog.btnPresetAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Enum.GetValues<ExportChannel>(), dialog.Plan.Channels);
            Assert.Single(Buttons(dialog), b => Equals(b.Content, "XYZ")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { ExportChannel.X, ExportChannel.Y, ExportChannel.Z }, dialog.Plan.Channels);
            Assert.Single(Buttons(dialog), b => Equals(b.Content, "xyuv")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { ExportChannel.CieX, ExportChannel.CieY, ExportChannel.CieU, ExportChannel.CieV }, dialog.Plan.Channels);
            Assert.Contains("_Azimuth_CieX_", dialog.tbExportSummary.Text);
            Assert.True(dialog.btnExport.IsEnabled);
        }
        finally { dialog.Close(); }
    });

    private static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is Button button) yield return button;
            else foreach (var nested in Buttons(child)) yield return nested;
        }
    }
}
