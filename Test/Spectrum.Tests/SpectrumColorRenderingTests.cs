using cvColorVision;
using System.Text.Json;

namespace Spectrum.Tests;

public sealed class SpectrumColorRenderingTests
{
    public static IEnumerable<object[]> ReferenceSpectra()
    {
        using var stream = typeof(SpectrumColorRenderingTests).Assembly.GetManifestResourceStream("Spectrum.Tests.color-rendering.json")!;
        foreach (var fixture in JsonSerializer.Deserialize<Fixture[]>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!)
            yield return [fixture];
    }

    // Independent Colour 0.4.7 fixtures protect the standard equations, reference
    // selection and table data; these are not frozen outputs of our implementation.
    [Theory]
    [MemberData(nameof(ReferenceSpectra))]
    public void StandardColorRenderingMatchesIndependentReference(Fixture fixture)
    {
        var result = SpectrumColorRendering.Calculate(fixture.Spectrum, 380, 1);
        Assert.Equal(ColorRenderingStatus.Valid, result.Status);
        Assert.InRange(Math.Abs(result.ColorTemperature!.Value - fixture.Cct), 0, 0.1);
        Assert.InRange(Math.Abs(result.Duv!.Value - fixture.Duv), 0, 1e-7);
        Assert.InRange(Math.Abs(result.Ra!.Value - fixture.Ra), 0, 0.05);
        Assert.Equal(15, result.Ri.Length);
        for (int i = 0; i < 15; i++) Assert.InRange(Math.Abs(result.Ri[i] - fixture.Ri[i]), 0, 0.05);
        Assert.Equal(result.Ri.Take(8).Average(), result.Ra.Value, 10);
        Assert.InRange(Math.Abs(result.MeanWavelength!.Value - fixture.Mean), 0, 0.0001);
        if (fixture.Name == "FL4") Assert.True(result.Ri[8] < 0);
    }

    [Theory]
    [InlineData(0.1f)]
    [InlineData(1f)]
    public async Task ConcurrentSpectraKeepTheirOwnRenderingResults(float interval)
    {
        var fixtures = ReferenceSpectra().Select(row => (Fixture)row[0])
            .Where(fixture => fixture.Name is "D65" or "Planck2856").ToArray();
        float[][] spectra = fixtures.Select(fixture => interval == 1f ? fixture.Spectrum : InterpolateToTenths(fixture.Spectrum)).ToArray();
        var results = await Task.WhenAll(spectra.Select(spectrum => Task.Run(() => SpectrumColorRendering.Calculate(spectrum, 380, interval))));

        for (int i = 0; i < results.Length; i++)
        {
            var result = results[i];
            Assert.Equal(ColorRenderingStatus.Valid, result.Status);
            Assert.InRange(Math.Abs(result.Ra!.Value - fixtures[i].Ra), 0, 0.05);
            var single = SpectrumColorRendering.Calculate(spectra[i], 380, interval);
            Assert.Equal(single.ColorTemperature, result.ColorTemperature);
            Assert.Equal(single.Duv, result.Duv);
            Assert.Equal(single.Ri, result.Ri);
            Assert.NotSame(single.Ri, result.Ri);
        }
        Assert.NotSame(results[0].Ri, results[1].Ri);
    }

    [Fact]
    public void InapplicableOrCorruptSpectraHaveNoFabricatedCri()
    {
        float[] narrow = Enumerable.Range(380, 401).Select(w => (float)Math.Exp(-Math.Pow((w - 555) / 5d, 2))).ToArray();
        var monochromatic = SpectrumColorRendering.Calculate(narrow, 380, 1);
        Assert.NotEqual(ColorRenderingStatus.Valid, monochromatic.Status);
        Assert.Null(monochromatic.Ra);
        Assert.Empty(monochromatic.Ri);
        Assert.InRange(monochromatic.MeanWavelength!.Value, 554.99, 555.01);

        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, -0.01f })
        {
            float[] spectrum = Enumerable.Repeat(1f, 401).ToArray();
            spectrum[100] = bad;
            var result = SpectrumColorRendering.Calculate(spectrum, 380, 1);
            Assert.Equal(ColorRenderingStatus.InvalidSpectrum, result.Status);
            Assert.Null(result.Ra);
            Assert.Null(result.MeanWavelength);
        }
        Assert.Null(SpectrumColorRendering.Calculate(new float[401], 380, 1).Ra);
        Assert.Equal(ColorRenderingStatus.InsufficientWavelengthRange, SpectrumColorRendering.Calculate(new[] { 1f, 1f }, 500, 1).Status);
        Assert.Equal(ColorRenderingStatus.SamplingTooCoarse, SpectrumColorRendering.Calculate(Enumerable.Repeat(1f, 41).ToArray(), 380, 10).Status);
    }

    [Fact]
    public void SpectralCentroidUsesMeasuredBandAndIncludesEndpoints()
    {
        var result = SpectrumColorRendering.Calculate(new[] { 1f, 2f, 3f }, 400, 10);
        Assert.Equal(412.5, result.MeanWavelength!.Value, 8);
        var scaled = SpectrumColorRendering.Calculate(new[] { 10f, 20f, 30f }, 400, 10);
        Assert.Equal(result.MeanWavelength, scaled.MeanWavelength);
    }

    [Fact]
    public void AbiPaddingIsExcludedAndHistoricalValuesAreRecomputed()
    {
        var fixture = (Fixture)ReferenceSpectra().First()[0];
        float[] values = new float[10000];
        InterpolateToTenths(fixture.Spectrum).CopyTo(values, 0);
        var result = SpectrumColorRendering.Apply(new COLOR_PARA
        {
            fPL = values, fSpect1 = 380, fSpect2 = 780, fInterval = 0.1f,
            fLav = 0, fRa = 43, fRi = new float[15]
        });
        Assert.InRange(Math.Abs(result.fLav - fixture.Mean), 0, 0.01);
        Assert.Equal(15, result.fRi.Length);
        Assert.InRange(Math.Abs(result.fRa - fixture.Ra), 0, 0.05);
        for (int i = 0; i < 15; i++) Assert.InRange(Math.Abs(result.fRi[i] - fixture.Ri[i]), 0, 0.05);
        Assert.Equal(values, result.fPL);
    }

    private static float[] InterpolateToTenths(float[] spectrum)
    {
        float[] values = new float[4001];
        for (int i = 0; i < values.Length; i++)
        {
            int left = i / 10;
            values[i] = spectrum[left] + (spectrum[Math.Min(left + 1, 400)] - spectrum[left]) * (i % 10 / 10f);
        }
        return values;
    }

    public sealed class Fixture
    {
        public string Name { get; set; } = "";
        public float[] Spectrum { get; set; } = [];
        public double[] Xy { get; set; } = [];
        public double Duv { get; set; }
        public double Cct { get; set; }
        public double Ra { get; set; }
        public double[] Ri { get; set; } = [];
        public double Mean { get; set; }
    }
}
