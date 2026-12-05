using ColorVision.Engine.FlowProcessing.PostProcess.IVL;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class IvlSpectrumCsvExportTests
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void ExportPreservesTheLegacyBytesAndCulture(string cultureName)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        var directory = Directory.CreateTempSubdirectory("cv-ivl-spectrum-");
        string path = Path.Combine(directory.FullName, "spectrum.csv");
        try
        {
            CultureInfo culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            File.WriteAllText(path, "previous");
            var result = new ViewResultSpectrum
            {
                CreateTime = null,
                V = 1.25f,
                I = -0.5f,
                Lv = "光谱",
                SpectralDatas = [new SpectralData { AbsoluteSpectrum = 0.25 }, new SpectralData { AbsoluteSpectrum = -0.0 }]
            };
            new ObservableCollection<ViewResultSpectrum> { result }.SaveToCsv(path);

            const string columns = "Time,Meas_id,Voltage/V,Current/mA,Lv(cd/m2),IP,BlueLight,cx,cy,u',v',CCT(K),Dominant Wavelength(nm),Saturation(%),Peak Wavelength(nm),FWHM";
            string header = columns + "," + string.Join(",", Enumerable.Range(380, 401)) + Environment.NewLine;
            string values = $",1,{1.25f},{-0.5f},光谱,,,0,0,0,0,0,0,0,0,0,{0.25},{-0.0}," + Environment.NewLine;
            byte[] expected = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(header + values)];
            Assert.Equal(expected, File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public void FailedExportKeepsTheExistingFile()
    {
        var directory = Directory.CreateTempSubdirectory("cv-ivl-spectrum-");
        string path = Path.Combine(directory.FullName, "spectrum.csv");
        try
        {
            File.WriteAllText(path, "previous");
            var valid = new ViewResultSpectrum { SpectralDatas = [new SpectralData { AbsoluteSpectrum = 0.25 }] };
            var invalid = new ViewResultSpectrum { SpectralDatas = [null!] };
            Assert.Throws<NullReferenceException>(() => new ObservableCollection<ViewResultSpectrum> { valid, invalid }.SaveToCsv(path));
            Assert.Equal("previous", File.ReadAllText(path));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }
}
