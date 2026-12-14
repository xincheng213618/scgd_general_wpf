using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
        var (exposureTime, luminanceCoefficient, count) = ReadHeader(reader);
        ValidateExposureAndCount(exposureTime, count);
        double[] wavelengths = ReadValues(reader, count);
        double[] coefficients = ReadValues(reader, count);
        ValidateWavelengths(wavelengths);
        ValidateCoefficients(coefficients);
        return new(exposureTime, luminanceCoefficient, Array.AsReadOnly(wavelengths), coefficients, fullPath);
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
            throw new InvalidDataException($"Invalid magnitude calibration exposure time: {exposureTime}.");
        if (count < 2)
            throw new InvalidDataException($"Invalid magnitude calibration point count: {count}.");
    }

    private static void ValidateWavelengths(double[] wavelengths)
    {
        for (int index = 0; index < wavelengths.Length; index++)
        {
            double value = wavelengths[index];
            if (!double.IsFinite(value))
                throw new InvalidDataException($"Wavelength at index {index} is not finite.");
            if (index > 0 && value <= wavelengths[index - 1])
                throw new InvalidDataException($"Wavelengths must be strictly increasing; index {index} contains {value}.");
        }
    }

    private static void ValidateCoefficients(double[] coefficients)
    {
        for (int index = 0; index < coefficients.Length; index++)
        {
            if (!double.IsFinite(coefficients[index]))
                throw new InvalidDataException($"Coefficient at index {index} must be finite.");
        }
    }
}
