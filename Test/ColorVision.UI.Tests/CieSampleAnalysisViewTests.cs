using ColorVision.ImageEditor.Cie;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.UI.Tests;

public sealed class CieSampleAnalysisViewTests
{
    [Fact]
    public void FilterKeepsSampleColorsAndSessionReloadUsesNewSampleOrder()
    {
        WpfTestHost.Invoke(() =>
        {
            var settings = new CieAnalysisSettings();
            IReadOnlyList<CieAnalysisSample> samples = CieAnalysisIO.ImportSamples(
                "Name,x,y,Y,Group\nFirst,0.30,0.31,40,Shared\nSecond,0.31,0.32,40,Other\nThird,0.32,0.33,40,Shared", settings);
            var view = new CieSampleAnalysisView();
            view.AddSamples(samples);
            var filter = Assert.IsType<TextBox>(view.FindName("SampleFilter"));
            var grid = Assert.IsType<DataGrid>(view.FindName("SamplesGrid"));

            filter.Text = "shared";
            Assert.Equal("Third", Assert.IsType<CieAnalysisRow>(grid.SelectedItem).Name);
            Assert.Equal(
                new[] { ("First", Colors.RoyalBlue), ("Third", Colors.SeaGreen) },
                view.Diagram.Markers.Select(marker => (marker.Name, marker.Color)));

            view.SetReference(samples[2].Id);
            Assert.Equal(Colors.Black, view.Diagram.Markers[1].Color);
            Assert.Equal("Third", Assert.IsType<CieAnalysisRow>(grid.SelectedItem).Name);

            view.LoadSession(new CieAnalysisSession { Settings = settings, Samples = [samples[2], samples[0]] });
            Assert.Equal(
                new[] { ("Third", Colors.RoyalBlue), ("First", Colors.OrangeRed) },
                view.Diagram.Markers.Select(marker => (marker.Name, marker.Color)));
        });
    }
}
