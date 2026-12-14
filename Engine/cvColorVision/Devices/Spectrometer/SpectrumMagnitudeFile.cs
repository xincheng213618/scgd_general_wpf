using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace cvColorVision;

/// <summary>Immutable contents of a native Magiude.dat file. Coefficients may be signed.</summary>
public sealed class SpectrumMagnitudeFile
{
    private const int HeaderSize = sizeof(ulong) + sizeof(float) + sizeof(int) + sizeof(ulong);

    private SpectrumMagnitudeFile(float exposureTime, int luminanceCoefficient,
        ReadOnlyCollection<double> wavelengths, double[] coefficients, string? sourcePath)
    {
        ExposureTime = exposureTime;
        LuminanceCoefficient = luminanceCoefficient;
        Wavelengths = wavelengths;
        Coefficients = Array.AsReadOnly(coefficients);
        SourcePath = sourcePath;
    }

    public ulong DataLength => HeaderSize + (ulong)Count * 2 * sizeof(double);
    public float ExposureTime { get; }
    public int LuminanceCoefficient { get; }
    public int Count => Wavelengths.Count;
    public ReadOnlyCollection<double> Wavelengths { get; }
    public ReadOnlyCollection<double> Coefficients { get; }
    public string? SourcePath { get; }

    // Preflight uses only the binary layout. Editing also checks the numerical data.
    internal static (float ExposureTime, int LuminanceCoefficient, int Count) ReadHeader(BinaryReader reader)
    {
        long length = reader.BaseStream.Length;
        if (length < HeaderSize)
            throw new InvalidDataException($"文件太小 ({length} bytes)，格式不正确");

        ulong dataLength = reader.ReadUInt64();
        if (dataLength != (ulong)length)
            throw new InvalidDataException($"文件头DataLength={dataLength}，文件大小={length}，格式不匹配");

        float exposureTime = reader.ReadSingle();
        int luminanceCoefficient = reader.ReadInt32();
        ulong count = reader.ReadUInt64();
        if (count > int.MaxValue)
            throw new InvalidDataException($"标定数据点数量过大: {count}");

        long expected = (long)count * 2 * sizeof(double);
        if (length - HeaderSize != expected)
            throw new InvalidDataException($"标定数据长度不匹配，{count} 个标定点应为 {expected} bytes，实际为 {length - HeaderSize} bytes");
        return (exposureTime, luminanceCoefficient, (int)count);
    }

    public static SpectrumMagnitudeFile Load(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string fullPath = Path.GetFullPath(filePath);
        using var reader = new BinaryReader(File.OpenRead(fullPath));
        return Read(reader, fullPath);
    }

    /// <summary>Validate the same stream whose hash was verified. The caller retains the file lock.</summary>
    public static string? ValidateCorrection(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        try
        {
            return Read(reader, null, SpectrumCalibrationGrid.Count).ValidateCorrectionGrid();
        }
        catch (InvalidDataException ex) { return ex.Message; }
    }

    public string? ValidateCorrectionGrid()
    {
        if (Count != SpectrumCalibrationGrid.Count) return CorrectionCountError(Count);
        for (int index = 0; index < Count; index++)
        {
            double expected = SpectrumCalibrationGrid.Start + SpectrumCalibrationGrid.Interval * index;
            if (Math.Abs(Wavelengths[index] - expected) > 1e-6)
                return $"第 {index + 1} 个波长应为 {expected:F1} nm，实际为 {Wavelengths[index]:G17} nm。";
        }
        return null;
    }

    private static string CorrectionCountError(int count) =>
        $"运行时幅值标定要求 {SpectrumCalibrationGrid.Count} 点，实际为 {count} 点。";

    private static SpectrumMagnitudeFile Read(BinaryReader reader, string? sourcePath, int? requiredCount = null)
    {
        var (exposureTime, luminanceCoefficient, count) = ReadHeader(reader);
        // Reject a noncanonical correction before allocating arrays from its declared count.
        if (requiredCount.HasValue && count != requiredCount.Value) throw new InvalidDataException(CorrectionCountError(count));
        ValidateExposureAndCount(exposureTime, count);
        double[] wavelengths = ReadValues(reader, count);
        double[] coefficients = ReadValues(reader, count);
        ValidateWavelengths(wavelengths);
        ValidateCoefficients(coefficients);
        return new(exposureTime, luminanceCoefficient, Array.AsReadOnly(wavelengths), coefficients, sourcePath);
    }

    public SpectrumMagnitudeFile WithCoefficients(IReadOnlyList<double> coefficients)
    {
        ArgumentNullException.ThrowIfNull(coefficients);
        double[] values = coefficients.ToArray();
        if (values.Length != Count)
            throw new ArgumentException($"Expected {Count} coefficients, but received {values.Length}.", nameof(coefficients));

        ValidateCoefficients(values);
        return new(ExposureTime, LuminanceCoefficient, Wavelengths, values, SourcePath);
    }

    /// <summary>Save a correction to a new file. Never replace the original or any existing file.</summary>
    public string SaveNew(string outputPath) => Save(outputPath, overwrite: false, hash: false, out _, default);

    /// <summary>SHA-256 is computed from the bytes written while the file is still exclusively held.</summary>
    public string SaveNew(string outputPath, out string sha256) => Save(outputPath, overwrite: false, hash: true, out sha256, default);

    /// <summary>Publish freshly generated calibration data, replacing the target only after a complete write.</summary>
    public static void SaveGenerated(string outputPath, float exposureTime, ReadOnlySpan<double> wavelengths,
        ReadOnlySpan<double> coefficients, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateExposureAndCount(exposureTime, wavelengths.Length);
        if (wavelengths.Length != coefficients.Length)
            throw new InvalidDataException("The wavelength and coefficient counts must match.");

        double[] grid = wavelengths.ToArray();
        double[] values = coefficients.ToArray();
        ValidateWavelengths(grid);
        ValidateCoefficients(values);
        var file = new SpectrumMagnitudeFile(exposureTime, 683, Array.AsReadOnly(grid), values, null);
        file.Save(outputPath, overwrite: true, hash: false, out _, cancellationToken);
    }

    private string Save(string outputPath, bool overwrite, bool hash, out string sha256, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        string fullPath = Path.GetFullPath(outputPath);
        if (string.Equals(fullPath, SourcePath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The source magnitude calibration file cannot be overwritten.");

        string? directory = Path.GetDirectoryName(fullPath);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Output directory does not exist: {directory}");

        string temporaryPath = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporaryPath, FileMode.CreateNew, hash ? FileAccess.ReadWrite : FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                using var writer = new BinaryWriter(stream);
                writer.Write(DataLength);
                writer.Write(ExposureTime);
                writer.Write(LuminanceCoefficient);
                writer.Write((ulong)Count);
                foreach (double value in Wavelengths)
                    writer.Write(value);
                foreach (double value in Coefficients)
                    writer.Write(value);
                writer.Flush();
                if ((ulong)stream.Length != DataLength)
                    throw new IOException($"Written magnitude calibration length {stream.Length} does not match expected length {DataLength}.");

                sha256 = string.Empty;
                if (hash)
                {
                    stream.Position = 0;
                    sha256 = Convert.ToHexString(SHA256.HashData(stream));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, fullPath, overwrite);
            return fullPath;
        }
        catch
        {
            File.Delete(temporaryPath);
            throw;
        }
    }

    private static double[] ReadValues(BinaryReader reader, int count)
    {
        double[] values = new double[count];
        for (int index = 0; index < count; index++)
            values[index] = reader.ReadDouble();
        return values;
    }

    private static void ValidateExposureAndCount(float exposureTime, int count)
    {
        if (!float.IsFinite(exposureTime) || exposureTime <= 0)
            throw new InvalidDataException($"积分时间 {exposureTime} 无效。");
        if (count < 2)
            throw new InvalidDataException($"幅值标定点数 {count} 无效。");
    }

    private static void ValidateWavelengths(double[] wavelengths)
    {
        for (int index = 0; index < wavelengths.Length; index++)
        {
            double value = wavelengths[index];
            if (!double.IsFinite(value))
                throw new InvalidDataException($"第 {index + 1} 个波长不是有限值。");
            if (index > 0 && value <= wavelengths[index - 1])
                throw new InvalidDataException($"波长必须严格递增，第 {index + 1} 个波长为 {value}。");
        }
    }

    private static void ValidateCoefficients(double[] coefficients)
    {
        for (int index = 0; index < coefficients.Length; index++)
        {
            if (!double.IsFinite(coefficients[index]))
                throw new InvalidDataException($"第 {index + 1} 个幅值系数无效。");
        }
    }
}
