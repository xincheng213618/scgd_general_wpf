#pragma warning disable CA1707
using cvColorVision;
using Spectrum.Data;
using Spectrum.Calibration.Correction;
using Spectrum.Models;
using System.IO;

namespace Spectrum.Tests;

public class SpectrumPluginCorrectionCalculatorTests
{
    [Fact]
    public void FullCorrection_UsesAbsoluteSpectrumAndPreservesDatHeader()
    {
        MagnitudeCalibrationFile source = CreateCanonicalFile(2d);
        ViewResultSpectrum measured = CreateResult(relativeValue: 0.5f, absoluteScale: 4f, brightness: 100f);
        (double Wavelength, double Value)[] standard = [(380d, 3d), (780d, 3d)];

        SpectrumCorrectionOutput output = SpectrumCorrectionCalculator.CorrectSpectrum(source, measured, standard);

        Assert.Equal(source.ExposureTime, output.CorrectedFile.ExposureTime);
        Assert.Equal(source.LuminanceCoefficient, output.CorrectedFile.LuminanceCoefficient);
        Assert.All(output.MeasuredValues, value => Assert.Equal(2d, value, 10));
        Assert.All(output.CorrectionFactors, factor => Assert.Equal(1.5d, factor, 10));
        Assert.All(output.CorrectedFile.Coefficients, coefficient => Assert.Equal(3d, coefficient, 10));
    }

    [Fact]
    public void BrightnessCorrection_ScalesAllCoefficientsWithoutOverwritingSource()
    {
        MagnitudeCalibrationFile source = CreateCanonicalFile(2d);

        MagnitudeCalibrationFile corrected = SpectrumCorrectionCalculator.CorrectBrightness(source, 150, 100);

        Assert.All(corrected.Coefficients, coefficient => Assert.Equal(3d, coefficient, 10));
        Assert.All(source.Coefficients, coefficient => Assert.Equal(2d, coefficient, 10));
    }

    [Fact]
    public void FullCorrection_AllowsLargeFiniteCorrectionFactor()
    {
        MagnitudeCalibrationFile source = CreateCanonicalFile(1d);
        ViewResultSpectrum measured = CreateResult(relativeValue: 1f, absoluteScale: 1f, brightness: 100f);
        (double Wavelength, double Value)[] standard = [(380d, 20d), (780d, 20d)];

        SpectrumCorrectionOutput output = SpectrumCorrectionCalculator.CorrectSpectrum(source, measured, standard);

        Assert.All(output.CorrectionFactors, factor => Assert.Equal(20d, factor, 10));
        Assert.All(output.CorrectedFile.Coefficients, coefficient => Assert.Equal(20d, coefficient, 10));
    }

    [Fact]
    public void Correction_AllowsSmallNonNegativeCorrectionFactor()
    {
        MagnitudeCalibrationFile source = CreateCanonicalFile(1d);
        ViewResultSpectrum measured = CreateResult(relativeValue: 1f, absoluteScale: 1f, brightness: 100f);
        (double Wavelength, double Value)[] standard = [(380d, 0.01d), (780d, 0.01d)];

        SpectrumCorrectionOutput output = SpectrumCorrectionCalculator.CorrectSpectrum(source, measured, standard);
        MagnitudeCalibrationFile brightness = SpectrumCorrectionCalculator.CorrectBrightness(source, 1, 100);

        Assert.All(output.CorrectionFactors, factor => Assert.Equal(0.01d, factor, 10));
        Assert.All(output.CorrectedFile.Coefficients, coefficient => Assert.Equal(0.01d, coefficient, 10));
        Assert.All(brightness.Coefficients, coefficient => Assert.Equal(0.01d, coefficient, 10));
    }

    [Fact]
    public void FullCorrection_InterpolatesIrregularReferenceAndFillsMissingFactors()
    {
        MagnitudeCalibrationFile source = CreateCanonicalFile(2d);
        ViewResultSpectrum measured = CreateResult(relativeValue: 0.5f, absoluteScale: 2f, brightness: 100f);
        measured.fPL[0] = -0.125f;
        measured.fPL[2001] = -0.0625f;
        measured.fPL[^1] = 0;
        (double Wavelength, double Value)[] standard = [(380d, 2d), (403.827d, 7.125d), (580d, 9.5d), (625.027d, 4.75d), (780d, 5.625d)];

        SpectrumCorrectionOutput output = SpectrumCorrectionCalculator.CorrectSpectrum(source, measured, standard);

        double[] wavelengths = standard.Select(point => point.Wavelength).ToArray();
        for (int index = 0; index < output.Wavelengths.Length; index++)
        {
            double wavelength = output.Wavelengths[index];
            int upper = Array.BinarySearch(wavelengths, wavelength);
            if (upper >= 0)
            {
                Assert.Equal(standard[upper].Value, output.StandardValues[index]);
                continue;
            }
            upper = ~upper;
            var (left, lowValue) = standard[upper - 1];
            var (right, highValue) = standard[upper];
            double expected = lowValue + (wavelength - left) / (right - left) * (highValue - lowValue);
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(output.StandardValues[index]));
        }
        Assert.Equal(-0.25d, output.MeasuredValues[0]);
        Assert.Equal(-0.125d, output.MeasuredValues[2001]);
        Assert.Equal(3, output.FilledFactorCount);
        Assert.Equal(output.CorrectionFactors[1], output.CorrectionFactors[0]);
        Assert.Equal(output.CorrectionFactors[2000] + 0.5 * (output.CorrectionFactors[2002] - output.CorrectionFactors[2000]), output.CorrectionFactors[2001]);
        Assert.Equal(output.CorrectionFactors[^2], output.CorrectionFactors[^1]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AbsoluteSpectrum_RejectsNonFiniteWavelengthMetadata(int field)
    {
        ViewResultSpectrum measured = CreateResult(relativeValue: 1f, absoluteScale: 1f, brightness: 100f);
        if (field == 0) measured.fSpect1 = float.NaN;
        if (field == 1) measured.fSpect2 = float.NaN;
        if (field == 2) measured.fInterval = float.NaN;

        Assert.Throws<InvalidOperationException>(() => SpectrumCorrectionCalculator.GetAbsoluteSpectrum(measured));
    }

    private static MagnitudeCalibrationFile CreateCanonicalFile(double coefficient)
    {
        double[] wavelengths = Enumerable.Range(0, 4001).Select(index => 380d + 0.1d * index).ToArray();
        double[] coefficients = Enumerable.Repeat(coefficient, wavelengths.Length).ToArray();
        string path = Path.Combine(Path.GetTempPath(), $"spectrum-plugin-correction-{Guid.NewGuid():N}.dat");
        try
        {
            SpectrumMagnitudeFile.SaveGenerated(path, 4f, wavelengths, coefficients, CancellationToken.None);
            return MagnitudeCalibrationFile.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static ViewResultSpectrum CreateResult(float relativeValue, float absoluteScale, float brightness)
    {
        COLOR_PARA data = new()
        {
            fSpect1 = 380,
            fSpect2 = 780,
            fInterval = 0.1f,
            fPL = Enumerable.Repeat(relativeValue, 4001).ToArray(),
            fPlambda = absoluteScale,
            fPh = brightness,
            fRi = Array.Empty<float>(),
        };
        return new ViewResultSpectrum(new SprectrumModel { Id = 1, ColorParam = data });
    }
}
