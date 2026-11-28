using Spectrum.Models;
using System.Globalization;
using System.IO;
using System.Text;

namespace Spectrum;

public static class SpectrumCsvExporter
{
    private static readonly CultureInfo CsvCulture = CultureInfo.InvariantCulture;
    private static readonly Encoding CsvEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    private static readonly CsvColumn[] NormalColumns =
    [
        new("No", result => result.Id),
        new("IP", result => result.IP),
        new("Luminance(Lv)(cd/m2)", result => result.Lv),
        new("Blue Light Intensity", result => result.Blue),
        new("CIEx", result => result.fCIEx),
        new("CIEy", result => result.fCIEy),
        new("CIEz", result => result.fCIEz),
        new("Cx", result => result.fx),
        new("Cy", result => result.fy),
        new("u'", result => result.fu),
        new("v'", result => result.fv),
        new("Correlated Color Temperature(CCT)(K)", result => result.Chromaticity.ColorTemperature),
        new("DW(Ld)(nm)", result => result.Chromaticity.DominantWavelength),
        new("Color Purity(%)", result => result.PurityPercent),
        new("Peak Wavelength(Lp)(nm)", result => result.fLp),
        new("Color Rendering(Ra)", result => result.ColorRendering.Ra),
        new("FWHM", result => result.fHW),
        new("Excitation Purity(%)", result => result.PurityPercent),
        new("CIE2015X", result => result.fCIEx2015),
        new("CIE2015Y", result => result.fCIEy2015),
        new("CIE2015Z", result => result.fCIEz2015),
        new("CIE2015x", result => result.fx2015),
        new("CIE2015y", result => result.fy2015),
        new("CIE2015u", result => result.fu2015),
        new("CIE2015v", result => result.fv2015)
    ];

    private static readonly CsvColumn[] RenderingColumns =
    [
        new("Mean Wavelength(nm)", result => result.ColorRendering.MeanWavelength),
        .. Enumerable.Range(0, 15).Select(index => new CsvColumn($"R{index + 1}", result => result.RenderingIndices[index])),
        new("Color Rendering Status", result => result.ColorRendering.Status.ToString()),
        new("Duv", result => result.Chromaticity.Duv),
        new("Complementary Wavelength(nm)", result => result.Chromaticity.ComplementaryWavelength),
        new("Wavelength Status", result => result.Chromaticity.WavelengthStatus.ToString()),
        new("Temperature Status", result => result.Chromaticity.TemperatureStatus.ToString()),
        new("Purity Reference White", _ => "D65 (0.3127; 0.3290)")
    ];

    private static readonly CsvColumn[] EqeColumns =
    [
        new("No", result => result.Id),
        new("IP", result => result.IP),
        new("EQE(%)", result => result.EqePercent),
        new("LuminousFlux(lm)", result => result.LuminousFlux),
        new("RadiantFlux(W)", result => result.RadiantFlux),
        new("LuminousEfficacy(lm/W)", result => result.LuminousEfficacy),
        new("Cx", result => result.fx),
        new("Cy", result => result.fy),
        new("Correlated Color Temperature(CCT)(K)", result => result.Chromaticity.ColorTemperature),
        new("Peak Wavelength(Lp)(nm)", result => result.fLp),
        new("Excitation Purity(%)", result => result.PurityPercent),
        new("Voltage(V)", result => result.AcquisitionFluxMode == false ? null : result.V),
        new("Current(mA)", result => result.AcquisitionFluxMode == false ? null : result.I),
        new("CIE2015X", result => result.fCIEx2015),
        new("CIE2015Y", result => result.fCIEy2015),
        new("CIE2015Z", result => result.fCIEz2015),
        new("CIE2015x", result => result.fx2015),
        new("CIE2015y", result => result.fy2015),
        new("CIE2015u", result => result.fu2015),
        new("CIE2015v", result => result.fv2015)
    ];

    public static string CreateCsv(IReadOnlyList<ViewResultSpectrum> results, bool isEqeMode)
    {
        ArgumentNullException.ThrowIfNull(results);
        CsvExportSnapshot snapshot = Capture(results, isEqeMode, CancellationToken.None);
        using StringWriter writer = new(CsvCulture);
        WriteRows(writer, snapshot, CancellationToken.None);
        return writer.ToString();
    }

    public static async Task WriteAsync(
        string filePath,
        IReadOnlyList<ViewResultSpectrum> results,
        bool isEqeMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(results);
        CsvExportSnapshot snapshot = Capture(results, isEqeMode, cancellationToken);
        await Task.Run(() =>
        {
            using StreamWriter writer = new(filePath, append: false, CsvEncoding);
            WriteRows(writer, snapshot, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static CsvExportSnapshot Capture(
        IReadOnlyList<ViewResultSpectrum> results,
        bool isEqeMode,
        CancellationToken cancellationToken)
    {
        CsvColumn[] resultColumns = (isEqeMode
            ? EqeColumns.Concat([new CsvColumn("Color Rendering(Ra)", result => result.ColorRendering.Ra), new CsvColumn("DW(Ld)(nm)", result => result.Chromaticity.DominantWavelength), new CsvColumn("Color Purity(%)", result => result.PurityPercent)])
            : NormalColumns).Concat(RenderingColumns).ToArray();
        CsvResultSnapshot[] resultSnapshots = new CsvResultSnapshot[results.Count];
        HashSet<double> wavelengths = [];

        for (int index = 0; index < results.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ViewResultSpectrum result = results[index];
            IReadOnlyList<SpectralData> spectralData = result.SpectralDatas;
            CsvSampleSnapshot[] samples = spectralData.Count == 0 ? [] : new CsvSampleSnapshot[spectralData.Count];
            int sampleCount = 0;
            foreach (SpectralData sample in spectralData)
            {
                double wavelength = NormalizeWavelength(sample.Wavelength);
                if (!double.IsFinite(wavelength))
                    continue;
                samples[sampleCount++] = new CsvSampleSnapshot(wavelength, sample.AbsoluteSpectrum, sample.RelativeSpectrum);
                wavelengths.Add(wavelength);
            }

            resultSnapshots[index] = new CsvResultSnapshot(
                resultColumns.Select(column => column.GetValue(result)).ToArray(),
                samples.AsMemory(0, sampleCount));
        }

        return new CsvExportSnapshot(
            resultColumns.Select(column => column.Header).ToArray(),
            wavelengths.Order().ToArray(),
            resultSnapshots);
    }

    private static void WriteRows(TextWriter writer, CsvExportSnapshot snapshot, CancellationToken cancellationToken)
    {
        StringBuilder row = new();
        AppendFields(row, snapshot.Headers);
        foreach (double wavelength in snapshot.Wavelengths)
            row.Append(',').Append(FormatWavelength(wavelength));
        foreach (double wavelength in snapshot.Wavelengths)
            row.Append(",sp").Append(FormatWavelength(wavelength));
        cancellationToken.ThrowIfCancellationRequested();
        writer.WriteLine(row);

        Dictionary<double, CsvSampleSnapshot> samplesByWavelength = [];
        Span<char> numberBuffer = stackalloc char[32];
        foreach (CsvResultSnapshot result in snapshot.Results)
        {
            samplesByWavelength.Clear();
            samplesByWavelength.EnsureCapacity(result.Samples.Length);
            foreach (CsvSampleSnapshot sample in result.Samples.Span)
                samplesByWavelength.TryAdd(sample.Wavelength, sample);

            row.Clear();
            AppendFields(row, result.Values);
            foreach (double wavelength in snapshot.Wavelengths)
            {
                row.Append(',');
                if (samplesByWavelength.TryGetValue(wavelength, out CsvSampleSnapshot sample))
                    AppendSampleNumber(row, sample.AbsoluteSpectrum, numberBuffer);
            }
            foreach (double wavelength in snapshot.Wavelengths)
            {
                row.Append(',');
                if (samplesByWavelength.TryGetValue(wavelength, out CsvSampleSnapshot sample))
                    AppendSampleNumber(row, sample.RelativeSpectrum, numberBuffer);
            }
            cancellationToken.ThrowIfCancellationRequested();
            writer.WriteLine(row);
        }
    }

    private static void AppendSampleNumber(StringBuilder row, double value, Span<char> numberBuffer)
    {
        if (value.TryFormat(numberBuffer, out int written, provider: CsvCulture))
            row.Append(numberBuffer[..written]);
        else
            row.Append(value.ToString(CsvCulture));
    }

    private static double NormalizeWavelength(double wavelength) => Math.Round(wavelength, 6, MidpointRounding.AwayFromZero);

    private static string FormatWavelength(double wavelength) => wavelength.ToString("0.######", CsvCulture);

    private static void AppendFields(StringBuilder row, object?[] values)
    {
        for (int index = 0; index < values.Length; index++)
        {
            if (index > 0)
                row.Append(',');
            row.Append(Escape(FormatValue(values[index])));
        }
    }

    private static string FormatValue(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        IFormattable formattable => formattable.ToString(null, CsvCulture) ?? string.Empty,
        _ => value.ToString() ?? string.Empty
    };

    private static string Escape(string value)
    {
        if (!value.Contains(',') && !value.Contains('"') && !value.Contains('\r') && !value.Contains('\n'))
            return value;

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    private sealed record CsvColumn(string Header, Func<ViewResultSpectrum, object?> GetValue);
    private sealed record CsvExportSnapshot(string[] Headers, double[] Wavelengths, CsvResultSnapshot[] Results);
    private sealed record CsvResultSnapshot(object?[] Values, ReadOnlyMemory<CsvSampleSnapshot> Samples);
    private readonly record struct CsvSampleSnapshot(double Wavelength, double AbsoluteSpectrum, double RelativeSpectrum);
}
