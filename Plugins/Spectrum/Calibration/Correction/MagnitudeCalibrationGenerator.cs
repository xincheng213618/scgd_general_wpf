using System.Globalization;
using cvColorVision;
using System.IO;

namespace Spectrum.Calibration.Correction;

internal static class MagnitudeCalibrationGenerator
{
    internal static void Generate(float integrationTime, ReadOnlySpan<float> dark, ReadOnlySpan<float> light,
        string sourcePath, string wavelengthPath, string outputPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!dark.IsEmpty && dark.Length != light.Length)
            throw new InvalidDataException("暗数据与亮数据的有效点数不一致");

        double[] wavelengths = ReadWavelengths(wavelengthPath, light.Length);
        (double[] referenceWavelengths, double[] referenceEnergy) = ReadReference(sourcePath);

        double[] measuredEnergy = new double[light.Length];
        for (int index = 0; index < measuredEnergy.Length; index++)
        {
            // The legacy generator subtracts the raw samples at single precision.
            float corrected = dark.IsEmpty ? light[index] : light[index] - dark[index];
            if (!float.IsFinite(corrected))
                throw new InvalidDataException($"第 {index + 1} 个采样点的扣暗结果无效");
            measuredEnergy[index] = Math.Max(corrected, 0f);
        }

        var measured = new NaturalSpline(wavelengths, measuredEnergy, "波长标定");
        var reference = new NaturalSpline(referenceWavelengths, referenceEnergy, "标准光谱");
        double[] outputWavelengths = new double[SpectrumCalibrationGrid.Count];
        double[] coefficients = new double[outputWavelengths.Length];
        for (int index = 0; index < outputWavelengths.Length; index++)
        {
            double wavelength = index * SpectrumCalibrationGrid.Interval + SpectrumCalibrationGrid.Start;
            double measuredValue = measured.Evaluate(wavelength);
            double coefficient = measuredValue == 0 ? 0 : reference.Evaluate(wavelength) / measuredValue;
            if (!double.IsFinite(measuredValue) || !double.IsFinite(coefficient))
                throw new InvalidDataException($"波长 {wavelength:G} nm 的幅值系数无效");
            outputWavelengths[index] = wavelength;
            coefficients[index] = coefficient;
        }

        cancellationToken.ThrowIfCancellationRequested();
        SpectrumMagnitudeFile.SaveGenerated(outputPath, integrationTime, outputWavelengths, coefficients, cancellationToken);
    }

    private static double[] ReadWavelengths(string path, int sampleCount)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("未选择波长标定文件");

        using FileStream stream = File.OpenRead(path);
        using BinaryReader reader = new(stream);
        long payloadLength = stream.Length - sizeof(ulong);
        if (payloadLength < 0 || payloadLength % sizeof(double) != 0 || reader.ReadUInt64() != (ulong)stream.Length)
            throw new InvalidDataException("波长文件无效，文件头或数据长度不正确");

        long wavelengthCount = payloadLength / sizeof(double);
        if (wavelengthCount != sampleCount)
            throw new InvalidDataException($"亮数据有效点数 {sampleCount} 与波长标定点数 {wavelengthCount} 不一致");
        if (wavelengthCount < 2)
            throw new InvalidDataException("波长标定至少需要两个数据点");

        double[] wavelengths = new double[sampleCount];
        for (int index = 0; index < wavelengths.Length; index++)
        {
            wavelengths[index] = reader.ReadDouble();
            if (!double.IsFinite(wavelengths[index]))
                throw new InvalidDataException($"第 {index + 1} 个标定波长无效");
        }
        return wavelengths;
    }

    private static (double[] Wavelengths, double[] Energy) ReadReference(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("未选择标准光谱文件");

        using StreamReader reader = File.OpenText(path);
        string? header = reader.ReadLine();
        if (header == null || !header.StartsWith("NUM:", StringComparison.Ordinal)
            || !int.TryParse(header.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)
            || count < 2)
            throw new InvalidDataException("标准光谱文件的 NUM 点数无效");

        List<double> wavelengths = [];
        List<double> energy = [];
        for (int index = 0; index < count; index++)
        {
            ReadOnlySpan<char> row = reader.ReadLine().AsSpan().Trim();
            int separator = row.IndexOfAny(' ', '\t');
            if (separator < 0
                || !int.TryParse(row[..separator], NumberStyles.Integer, CultureInfo.InvariantCulture, out int wavelength)
                || !float.TryParse(row[separator..], NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                || !float.IsFinite(value))
                throw new InvalidDataException($"标准光谱文件第 {index + 2} 行无效");
            wavelengths.Add(wavelength);
            energy.Add(value);
        }
        while (reader.ReadLine() is string trailing)
        {
            if (!string.IsNullOrWhiteSpace(trailing))
                throw new InvalidDataException($"标准光谱文件包含超过 NUM:{count} 的数据行");
        }
        return (wavelengths.ToArray(), energy.ToArray());
    }

    private sealed class NaturalSpline
    {
        private readonly double[] wavelengths;
        private readonly double[] energy;
        private readonly double[] secondDerivatives;

        internal NaturalSpline(double[] wavelengths, double[] energy, string fileType)
        {
            Array.Sort(wavelengths, energy);
            this.wavelengths = wavelengths;
            this.energy = energy;
            secondDerivatives = new double[wavelengths.Length];

            double[] diagonal = new double[wavelengths.Length - 1];
            double[] upper = new double[diagonal.Length];
            diagonal[0] = 1;
            for (int index = 1; index < wavelengths.Length; index++)
            {
                if (Width(index - 1) <= 0)
                    throw new InvalidDataException($"{fileType}存在重复的波长 {wavelengths[index]:G} nm");
            }

            // Solve the tridiagonal system with zero second derivatives at the endpoints.
            for (int index = 1; index < diagonal.Length; index++)
            {
                double lower = Width(index - 1);
                upper[index] = Width(index);
                double elimination = lower / diagonal[index - 1];
                diagonal[index] = 2 * (lower + upper[index]) - elimination * upper[index - 1];
                secondDerivatives[index] = 6 * (Slope(index) - Slope(index - 1)) - elimination * secondDerivatives[index - 1];
            }
            for (int index = diagonal.Length - 1; index >= 1; index--)
                secondDerivatives[index] = (secondDerivatives[index] - upper[index] * secondDerivatives[index + 1]) / diagonal[index];
        }

        private double Width(int index) => wavelengths[index + 1] - wavelengths[index];
        private double Slope(int index) => (energy[index + 1] - energy[index]) / Width(index);

        internal double Evaluate(double wavelength)
        {
            if (wavelength <= wavelengths[0])
                return (Slope(0) - Width(0) * secondDerivatives[1] / 6) * (wavelength - wavelengths[0]) + energy[0];
            if (wavelength >= wavelengths[^1])
            {
                int lastSegment = wavelengths.Length - 2;
                double slope = Width(lastSegment) * secondDerivatives[lastSegment] / 6 + Slope(lastSegment);
                return slope * (wavelength - wavelengths[^1]) + energy[^1];
            }

            int knot = Array.BinarySearch(wavelengths, wavelength);
            int segment = (knot >= 0 ? knot : ~knot) - 1;
            double dx = wavelength - wavelengths[segment];
            double width = Width(segment);
            double a = (secondDerivatives[segment + 1] - secondDerivatives[segment]) / (6 * width);
            double b = secondDerivatives[segment] / 2;
            double c = Slope(segment) - secondDerivatives[segment + 1] * width / 6 - secondDerivatives[segment] * width / 3;
            return ((a * dx + b) * dx + c) * dx + energy[segment];
        }
    }
}
