using Conoscope.Core;
using System.Windows;
using System.Windows.Controls;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class AdvancedExportDialogTests
{
    [Fact]
    public Task RestoredChannelsFollowExportOrderWithoutChangingSavedSettings() => ConoscopeSta.Run(() =>
    {
        ExportChannel[] saved = [ExportChannel.Contrast, ExportChannel.CieU, ExportChannel.Y, ExportChannel.Y];
        AdvancedExportSettings settings = new() { Channels = [.. saved], FilePrefix = "Sample" };
        AdvancedExportDialog dialog = new(settings);
        try
        {
            Assert.Equal(new[] { ExportChannel.Y, ExportChannel.CieU, ExportChannel.Contrast }, Selected(dialog));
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
            Assert.Equal(new[] { ExportChannel.Y }, Selected(dialog));
            var presets = ((Panel)dialog.btnPresetAll.Parent).Children.OfType<Button>();
            dialog.btnPresetAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Enum.GetValues<ExportChannel>(), Selected(dialog));
            presets.Single(b => Equals(b.Content, "XYZ")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { ExportChannel.X, ExportChannel.Y, ExportChannel.Z }, Selected(dialog));
            presets.Single(b => Equals(b.Content, "xyuv")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { ExportChannel.CieX, ExportChannel.CieY, ExportChannel.CieU, ExportChannel.CieV }, Selected(dialog));
            Assert.Contains("_Azimuth_CieX_", dialog.tbExportSummary.Text);
            Assert.True(dialog.btnExport.IsEnabled);
        }
        finally { dialog.Close(); }
    });

    private static IEnumerable<ExportChannel> Selected(AdvancedExportDialog dialog) =>
        dialog.channelOptions.Children.OfType<CheckBox>().Where(box => box.IsChecked == true).Select(box => (ExportChannel)box.Tag);
}
