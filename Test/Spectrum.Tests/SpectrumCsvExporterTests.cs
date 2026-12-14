using cvColorVision;
using Spectrum.Data;
using Spectrum.Models;
using System.Globalization;
using System.IO;

namespace Spectrum.Tests;

public sealed class SpectrumCsvExporterTests
{
    [Fact]
    public async Task NormalExportUsesNormalColumnsAndActualSpectrumPairs()
    {
        ViewResultSpectrum result = CreateResult(500, 2, [0.25f, 0.5f, 1f], id: 42);

        string csv = await ExportTextAsync([result], isEqeMode: false);
        string[] lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.StartsWith("No,IP,Luminance(Lv)(cd/m2),Blue Light Intensity", lines[0]);
        Assert.EndsWith(",500,502,504,sp500,sp502,sp504", lines[0]);
        Assert.DoesNotContain("EQE(%)", lines[0]);
        Assert.DoesNotContain("Voltage", lines[0]);
        Assert.DoesNotContain("Current", lines[0]);
        Assert.EndsWith(",2.5,5,10,0.25,0.5,1", lines[1]);
    }

    [Fact]
    public async Task EqeExportUsesEqeColumns()
    {
        ViewResultSpectrum result = CreateResult(500, 2, [1f, 0.5f]);
        result.Eqe = 0.1234;
        result.LuminousFlux = 12.5f;
        result.RadiantFlux = 2.5;
        result.LuminousEfficacy = 5;
        result.V = 4.2f;
        result.I = 20f;

        string csv = await ExportTextAsync([result], isEqeMode: true);
        string header = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0];

        Assert.StartsWith("No,IP,EQE(%),LuminousFlux(lm),RadiantFlux(W),LuminousEfficacy(lm/W)", header);
        Assert.Contains("Voltage(V),Current(mA)", header);
        Assert.DoesNotContain("Luminance(Lv)(cd/m2)", header);
        Assert.Contains(",12.34,12.5,2.5,5,", csv);
    }

    [Fact]
    public void EqeRecalculationUpdatesRecordModeAndRollbackRestoresIt()
    {
        var result = CreateResult(500, 2, [1f, 0.5f]);
        result.AcquisitionFluxMode = false;
        var previous = result.CaptureEqeState();
        result.CalculateEqeParams(4.2f, 20);
        Assert.True(result.AcquisitionFluxMode);
        Assert.Equal("Luminance", result.CreateRawExportRecord(true).Mode);
        Assert.Equal("W/(sr*m^2*nm)", result.CreateRawExportRecord(true).AbsoluteUnit);
        result.RestoreEqeState(previous);
        Assert.False(result.AcquisitionFluxMode);
    }

    [Fact]
    public async Task ExportUsesNonOneNanometerSamplingWithoutInventingColumns()
    {
        ViewResultSpectrum result = CreateResult(400, 2.5f, [1f, 0.8f, 0.6f]);

        string header = (await ExportTextAsync([result], isEqeMode: false))
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0];

        Assert.EndsWith(",400,402.5,405,sp400,sp402.5,sp405", header);
        Assert.DoesNotContain(",401,", header);
    }

    [Fact]
    public async Task ExportUsesInvariantNumbersAndEscapesCsvText()
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            ViewResultSpectrum result = CreateResult(500, 2, [1.25f]);
            result.IP = "sample,\"quoted\"\nnext";
            result.Lv = "1,25";
            result.fx = 1.25f;

            string csv = await ExportTextAsync([result], isEqeMode: false);

            Assert.Contains("\"sample,\"\"quoted\"\"\nnext\"", csv);
            Assert.Contains(",\"1,25\",", csv);
            Assert.Contains(",1.25,", csv);
            Assert.DoesNotContain(",1,25,", csv);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task ExportAlignsSparseRowsAndKeepsTheFirstRoundedWavelength()
    {
        ViewResultSpectrum first = CreateResult(500, 2, [1f, 0.5f, 0.25f, 0.125f, 0.0625f]);
        first.SpectralDatas[1].Wavelength = 500.00000025;
        first.SpectralDatas[2].Wavelength = double.NaN;
        first.SpectralDatas[3].Wavelength = double.PositiveInfinity;
        first.SpectralDatas[4].Wavelength = 503.5;
        first.SpectralDatas[4].AbsoluteSpectrum = double.PositiveInfinity;
        first.SpectralDatas[4].RelativeSpectrum = BitConverter.Int64BitsToDouble(long.MinValue);
        ViewResultSpectrum second = CreateResult(501, 2.5f, [0.25f, 0.5f], id: 2);

        ViewResultSpectrum third = CreateResult(500, 2, [0.25f], id: 3);
        third.SpectralDatas[0].Wavelength = 0;

        string[] rows = (await ExportTextAsync([first, second, third], isEqeMode: false))
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.EndsWith(",0,500,501,503.5,sp0,sp500,sp501,sp503.5", rows[0]);
        Assert.EndsWith(",,10,,Infinity,,1,,-0", rows[1]);
        Assert.EndsWith(",,,2.5,5,,,0.25,0.5", rows[2]);
        Assert.EndsWith(",2.5,,,,0.25,,,", rows[3]);
    }


    [Fact]
    public async Task WriteAsyncUsesTheSnapshotCapturedAtCallTime()
    {
        ViewResultSpectrum result = CreateResult(500, 2, [1f, 0.5f]);
        result.IP = "before-export";
        string filePath = Path.Combine(Path.GetTempPath(), $"spectrum-export-{Guid.NewGuid():N}.csv");
        try
        {
            Task writeTask = SpectrumCsvExporter.WriteAsync(filePath, [result], isEqeMode: false);
            result.IP = "after-export";
            result.SpectralDatas[0].Wavelength = 599;
            result.SpectralDatas[0].AbsoluteSpectrum = 777;
            result.SpectralDatas[0].RelativeSpectrum = 77;
            await writeTask;

            string csv = await File.ReadAllTextAsync(filePath);
            Assert.Contains("before-export", csv);
            Assert.DoesNotContain("after-export", csv);
            string[] rows = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.EndsWith(",500,502,sp500,sp502", rows[0]);
            Assert.EndsWith(",10,5,1,0.5", rows[1]);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Fact]
    public void EqeRecalculationClearsDerivedValuesWhenInputsBecomeUnavailable()
    {
        ViewResultSpectrum result = CreateResult(500, 2, [1f, 0.5f]);
        result.CalculateEqeParams(5, 10);
        Assert.NotNull(result.LuminousEfficacy);
        Assert.NotEqual(0, result.RadiantFlux);

        result.CalculateEqeParams(0, 0);
        Assert.Null(result.LuminousEfficacy);

        result.fPL = [];
        result.CalculateEqeParams(5, 10);
        Assert.Equal(0, result.RadiantFlux);
    }

    internal static async Task<string> ExportTextAsync(IReadOnlyList<ViewResultSpectrum> results, bool isEqeMode)
    {
        string path = Path.Combine(Path.GetTempPath(), $"spectrum-export-{Guid.NewGuid():N}.csv");
        try
        {
            await SpectrumCsvExporter.WriteAsync(path, results, isEqeMode);
            return await File.ReadAllTextAsync(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static ViewResultSpectrum CreateResult(float start, float interval, float[] values, int id = 1)
    {
        COLOR_PARA data = new()
        {
            fSpect1 = start,
            fSpect2 = start + interval * (values.Length - 1),
            fInterval = interval,
            fPL = values,
            fPlambda = 10,
            fPh = 100,
            fx = 0.25f,
            fy = 0.3f
        };
        return new ViewResultSpectrum(new SprectrumModel { Id = id, ColorParam = data });
    }
}
