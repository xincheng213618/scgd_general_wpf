using ColorVision.ImageEditor.Cie;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class CieSampleAnalysisViewTests
{
    [Fact]
    public void BackgroundCacheKeepsCustomProfilesAndThemesIndependent()
    {
        WpfTestHost.Invoke(() =>
        {
            var small = new CieDiagramProfile(CieDiagramKind.Cie1931xy, "small xy", string.Empty,
                new Rect(0, 0, 0.8, 0.9), new Rect(44, 20, 125, 135), new Size(200, 220));
            var large = new CieDiagramProfile(CieDiagramKind.Cie1931xy, "large xy", string.Empty,
                new Rect(0, 0, 0.8, 0.9), new Rect(56, 30, 200, 210), new Size(300, 320));

            BitmapSource first = CieBackgroundCache.Get(small);
            BitmapSource second = CieBackgroundCache.Get(large);
            BitmapSource dark = CieBackgroundCache.Get(small, dark: true);

            Assert.Equal((200, 220), (first.PixelWidth, first.PixelHeight));
            Assert.Equal((300, 320), (second.PixelWidth, second.PixelHeight));
            Assert.NotSame(first, dark);
            Assert.Same(first, CieBackgroundCache.Get(small));
            Assert.Same(dark, CieBackgroundCache.Get(small, dark: true));
        });
    }

    [Theory]
    [InlineData(false, 0xFFFFFFFFu, 0xFFF8F8F8u)]
    [InlineData(true, 0xFF000000u, 0xFF000000u)]
    public void BackgroundKeepsSpectrumAndMarginsWhenThePlotIsClipped(bool dark, uint margin, uint outsideSpectrum)
    {
        WpfTestHost.Invoke(() =>
        {
            var profile = new CieDiagramProfile(CieDiagramKind.Cie1931xy, "clipped xy", string.Empty,
                new Rect(0.1, 0.1, 0.53, 0.73), new Rect(-15.9, 10.5, 600.9, 570.75), new Size(510, 480));

            BitmapSource bitmap = CieBackgroundRenderer.Render(profile, dark);

            Assert.Equal(margin, ReadPixel(480, 3));
            Assert.Equal(0xFF00FF84u, ReadPixel(25, 221));
            Assert.Equal(0xFFA4FF00u, ReadPixel(278, 221));
            Assert.Equal(outsideSpectrum, ReadPixel(389, 221));

            uint ReadPixel(int x, int y)
            {
                var pixel = new byte[4];
                bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                return BitConverter.ToUInt32(pixel);
            }
        });
    }

    [Fact]
    public void DenseOverlayKeepsMarkerOrderAndEmphasizesTheSelectedMatchOnce()
    {
        WpfTestHost.Invoke(() =>
        {
            var point = new CieChromaticity(0.31, 0.32);
            var selected = new CieMarker("selected", point, Colors.Black);
            var markers = Enumerable.Range(0, 20)
                .Select(index => new CieMarker(string.Empty, point, index % 2 == 0 ? Colors.Red : Colors.Blue))
                .ToArray();
            var overlay = new CieOverlayVisual();
            Size size = new(800, 800);
            overlay.Render(CieDiagramProfiles.Cie1931xy, size, size, 2, [], [selected, .. markers],
                showCctReference: false, showDaylightReference: false, selected);

            var ellipses = overlay.Drawing.Children.OfType<GeometryDrawing>()
                .Where(drawing => drawing.Geometry is EllipseGeometry).ToArray();
            Assert.Equal(2 * (markers.Length + 1), ellipses.Length);
            Assert.Equal(markers.Select(marker => marker.Color).Append(selected.Color),
                ellipses.Where(drawing => drawing.Brush != null).Select(drawing => Assert.IsType<SolidColorBrush>(drawing.Brush).Color));
            Assert.All(ellipses.Take(2 * markers.Length), drawing =>
                Assert.Equal(9, Assert.IsType<EllipseGeometry>(drawing.Geometry).RadiusX));
            Assert.All(ellipses.Skip(2 * markers.Length), drawing =>
                Assert.Equal(12, Assert.IsType<EllipseGeometry>(drawing.Geometry).RadiusX));
        });
    }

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

    [Fact]
    public void RefreshRespectsReferenceWhiteAndReplacementSampleWithSameId()
    {
        WpfTestHost.Invoke(() =>
        {
            var settings = new CieAnalysisSettings();
            IReadOnlyList<CieAnalysisSample> samples = CieAnalysisIO.ImportSamples(
                "Name,x,y,Y\nReference,0.31271,0.32902,100\nSample,0.325,0.34,82", settings);
            var view = new CieSampleAnalysisView();
            view.AddSamples(samples);
            CieAnalysisRow original = view.Rows[1];

            view.SetReference(samples[0].Id);
            view.SetReferenceWhite(new(0.34567, 0.35850), 100);

            CieAnalysisRow compared = view.Rows[1];
            Assert.Equal(original.Cct, compared.Cct);
            Assert.Equal(original.Uv, compared.Uv);
            Assert.NotEqual(original.Lab, compared.Lab);
            Assert.NotNull(compared.DeltaE00);

            CieAnalysisSample replacement = samples[1] with { Xyz = CieAnalysisMath.XyYToXyz(0.37, 0.37, 82) };
            CieAnalysisSession session = view.GetSession() with { Samples = [replacement, samples[0]] };
            view.LoadSession(session);

            CieAnalysisRow replaced = view.Rows[0];
            var expected = new CieAnalysisRow(replacement, samples[0], session.Settings);
            Assert.NotEqual(compared.Cct, replaced.Cct);
            Assert.Equal(expected.Cct, replaced.Cct);
            Assert.Equal(expected.Uv, replaced.Uv);
            Assert.Equal(expected.DeltaE00, replaced.DeltaE00);
        });
    }
}
