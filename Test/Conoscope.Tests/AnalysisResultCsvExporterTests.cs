using Conoscope.Analysis;
using System.Globalization;
using System.IO;
using System.Text;

namespace Conoscope.Tests;

public sealed class AnalysisResultCsvExporterTests
{
    [Fact]
    public void ContrastKeepsBomFieldOrderEscapingAndLocalizedRatioText()
    {
        string path = Path.GetTempFileName();
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            ContrastPointResult point = new(1, "A", "中心,\"A\"\r\nB", null, 0.1, 2.5,
                new("white.cvcie", 75, 100, 25, new(0.375, 0.5, 0, 0, 0)),
                new("black.cvcie", 1, 2, 1, new(0.25, 0.5, 0, 0, 0)), 50);

            AnalysisResultCsvExporter.WriteContrast(path, new([point]) { AlignmentNotice = "UI only" });

            const string header = "Index,PointKey,FocusPoint,Azimuth(deg),Polar(deg),Radius(deg),WhiteFile,WhiteX,WhiteY(cd/m2),WhiteZ,Whitex,Whitey,BlackFile,BlackX,BlackY(cd/m2),BlackZ,Blackx,Blacky,ContrastRatio,ContrastText";
            const string row = "1,A,\"中心,\"\"A\"\"\r\nB\",,0.10000000000000001,2.5,white.cvcie,75,100,25,0.375,0.5,black.cvcie,1,2,1,0.25,0.5,50,\"50,000:1\"";
            Assert.Equal(Encoding.UTF8.GetBytes($"\uFEFF{header}\r\n{row}\r\n"), File.ReadAllBytes(path));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            File.Delete(path);
        }
    }

    [Fact]
    public void ColorGamutKeepsBomStandardHeaderAndAllMeasurementFields()
    {
        string path = Path.GetTempFileName();
        try
        {
            ColorGamutStandard standard = new("Test,RGB", new(1, 0), new(0, 1), new(0, 0));
            ColorGamutPointResult point = new(2, "B", "Edge", 90, 20, null,
                new("R.cvcie", 2, 1, 1, new(0.5, 0.25, 0, 0, 0)),
                new("G.cvcie", 1, 2, 1, new(0.25, 0.5, 0, 0, 0)),
                new("B.cvcie", 1, 1, 2, new(0.25, 0.25, 0, 0, 0)), 0.03125, 0.5, 6.25);

            AnalysisResultCsvExporter.WriteColorGamut(path, new(standard, [point]) { AlignmentNotice = "UI only" });

            const string header = "Standard,Index,PointKey,FocusPoint,Azimuth(deg),Polar(deg),Radius(deg),RedFile,RedX,RedY(cd/m2),RedZ,Redx,Redy,GreenFile,GreenX,GreenY(cd/m2),GreenZ,Greenx,Greeny,BlueFile,BlueX,BlueY(cd/m2),BlueZ,Bluex,Bluey,SampleArea,StandardArea,Coverage(%)";
            const string row = "\"Test,RGB\",2,B,Edge,90,20,,R.cvcie,2,1,1,0.5,0.25,G.cvcie,1,2,1,0.25,0.5,B.cvcie,1,1,2,0.25,0.25,0.03125,0.5,6.25";
            Assert.Equal(Encoding.UTF8.GetBytes($"\uFEFF{header}\r\n{row}\r\n"), File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacementDeniedPreservesPreviousResultAndCleansTemporaryFile(bool contrast)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "previous result");
            ColorGamutStandard standard = new("Test", new(1, 0), new(0, 1), new(0, 0));
            // Allow direct writes but deny replacement, so an in-place writer would overwrite the file.
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Exception? error = Record.Exception(() =>
                {
                    if (contrast) AnalysisResultCsvExporter.WriteContrast(path, new([]));
                    else AnalysisResultCsvExporter.WriteColorGamut(path, new(standard, []));
                });
                Assert.True(error is IOException or UnauthorizedAccessException);
            }
            Assert.Equal("previous result", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.*.tmp"));
        }
        finally { File.Delete(path); }
    }
}
