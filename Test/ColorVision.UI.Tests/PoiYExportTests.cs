using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class PoiYExportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportRetainsCoordinateCultureAndBothStatisticsFormats(bool includeLegacyStats)
    {
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        string path = Path.GetTempFileName();
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var rows = new ObservableCollection<PoiResultCIEYData>
            {
                Point(1, "Center, \"A\"", 10.25),
                Point(2, "second-min", 10.25),
                Point(3, "first-max", 30.25),
                Point(4, "second-max", 30.25),
            };

            PoiResultCIEYData.SaveCsv(rows, path, includeLegacyStats);

            Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
            string[] lines = File.ReadAllLines(path);
            Assert.Equal("1,\"Center, \"\"A\"\"\",1,5|2,25,3,75|4,5,矩形,10.25", lines[1]);
            Assert.Contains(lines, line => line.StartsWith("Center Luminance,10.25,cd/m^2,", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.StartsWith("Average Luminance,20.25,cd/m^2,", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.StartsWith("Standard Deviation Lv,10,STDEV(Lv),", StringComparison.Ordinal));
            Assert.Equal(includeLegacyStats, lines.Contains("统计信息"));
            if (includeLegacyStats)
                Assert.Equal("Y,30.25,first-max,10.25,\"Center, \"\"A\"\"\",20.25,100,33.88", lines[^1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            File.Delete(path);
        }
    }

    [Fact]
    public void ExportKeepsNonFiniteSamplesAndTheUnnamedExtremeFallback()
    {
        string path = Path.GetTempFileName();
        try
        {
            var rows = new ObservableCollection<PoiResultCIEYData>
            {
                Point(41, string.Empty, double.NaN),
                Point(42, "finite", 3),
            };
            PoiResultCIEYData.SaveCsv(rows, path);

            string[] lines = File.ReadAllLines(path);
            Assert.EndsWith(",矩形,NaN", lines[1], StringComparison.Ordinal);
            Assert.Equal("Y,3,finite,NaN,P_41,NaN,NaN,NaN", lines[^1]);
        }
        finally { File.Delete(path); }
    }

    private static PoiResultCIEYData Point(int id, string name, double luminance) => new()
    {
        Point = new PoiPoint(id, -1, name, PoiShape.Rect, 1.5, 2.25, 3.75, 4.5),
        Y = luminance,
    };
}
