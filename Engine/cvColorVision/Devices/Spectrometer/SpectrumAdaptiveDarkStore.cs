using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace cvColorVision;

/// <summary>One measured dark spectrum containing only valid detector samples.</summary>
public sealed record SpectrumMeasuredDark(int DeviceType, float IntegralTime, int NumberOfAverage, ReadOnlyMemory<float> Samples);

/// <summary>Persists the measured zero and optional adaptive calibration in one file per spectrometer.</summary>
public sealed class SpectrumAdaptiveDarkStore
{
    private const string FolderName = "Spectrometer";
    private const ulong FileMagic = 0x00004B5241445643; // CVDARK followed by two zero bytes.
    private const int FileVersion = 1;
    private const int MeasuredVersion = 2;
    private readonly string storageDirectory;
    private readonly string[] legacyDirectories;

    public SpectrumAdaptiveDarkStore()
        : this(GetDefaultStorageDirectory(),
            Path.Combine(Environment.CurrentDirectory, FolderName),
            Path.Combine(AppContext.BaseDirectory, FolderName))
    {
    }

    public SpectrumAdaptiveDarkStore(string storageDirectory, params string[] legacyDirectories)
    {
        ArgumentNullException.ThrowIfNull(legacyDirectories);
        this.storageDirectory = GetDirectoryPath(storageDirectory);
        this.legacyDirectories = legacyDirectories.Select(GetDirectoryPath)
            .Where(directory => !StringComparer.OrdinalIgnoreCase.Equals(directory, this.storageDirectory))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private FileStream? Open(string fileName)
    {
        FileStream? stored = OpenIfPresent(Path.Combine(storageDirectory, fileName));
        if (stored != null)
            return stored;

        foreach (string directory in legacyDirectories)
        {
            FileStream? legacy = OpenIfPresent(Path.Combine(directory, fileName));
            if (legacy != null)
                return legacy;
        }
        return null;
    }

    public SpectrumAdaptiveDarkTable? Load(string serialNumber)
    {
        using var file = Open(GetFileName(serialNumber));
        if (file == null) return null;
        if (ReadMeasured(file, serialNumber) != null && file.Position == file.Length) return null;
        return Read(file);
    }

    // V2 prefixes the unmodified V1 or legacy table with one measured zero. A measurement
    // may exist without any table. Replacing either part must preserve the other verbatim.
    private static byte[]? ReadMeasuredBlock(FileStream? file)
    {
        if (file == null || file.Length < sizeof(ulong)) return null;
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt64() != FileMagic)
        {
            file.Position = 0;
            return null;
        }
        if (file.Length - file.Position < sizeof(int))
            throw InvalidFile(file, "incomplete dark calibration header");
        int version = reader.ReadInt32();
        if (version == FileVersion)
        {
            file.Position = 0;
            return null;
        }
        if (version != MeasuredVersion || file.Length - file.Position < sizeof(int))
            throw InvalidFile(file, "invalid dark calibration header");
        int size = reader.ReadInt32();
        if (size is <= SHA256.HashSizeInBytes or > 16384 || file.Length - file.Position < size)
            throw InvalidFile(file, "invalid measured dark length");
        return reader.ReadBytes(size);
    }

    public SpectrumMeasuredDark? LoadMeasured(string serialNumber)
    {
        using var file = Open(GetFileName(serialNumber));
        return file == null ? null : ReadMeasured(file, serialNumber);
    }

    private static SpectrumMeasuredDark? ReadMeasured(FileStream file, string serialNumber)
    {
        if (file.Length < sizeof(ulong)) throw InvalidFile(file, "incomplete data");
        if (ReadMeasuredBlock(file) is not { } block) return null;
        int length = block.Length - SHA256.HashSizeInBytes;
        if (!SHA256.HashData(block.AsSpan(0, length)).AsSpan().SequenceEqual(block.AsSpan(length)))
            throw InvalidFile(file, "measured dark checksum mismatch");
        using var payload = new MemoryStream(block, 0, length, writable: false);
        using var reader = new BinaryReader(payload, Encoding.UTF8);
        if (!string.Equals(reader.ReadString(), serialNumber, StringComparison.OrdinalIgnoreCase))
            throw InvalidFile(file, "measured dark serial number mismatch");
        int type = reader.ReadInt32();
        float time = reader.ReadSingle();
        int average = reader.ReadInt32();
        int count = reader.ReadInt32();
        if (count is < 1 or > SpectrumAdaptiveDarkTable.MaximumSampleCount || payload.Length - payload.Position != count * sizeof(float))
            throw InvalidFile(file, "invalid measured dark sample count");
        float[] samples = new float[count];
        for (int i = 0; i < count; i++) samples[i] = reader.ReadSingle();
        var measured = new SpectrumMeasuredDark(type, time, average, samples);
        Validate(measured);
        return measured;
    }

    private static void Validate(SpectrumMeasuredDark measured)
    {
        if (!SpectrumAdaptiveDarkTable.IsNativeIntegrationTime(measured.IntegralTime) || measured.NumberOfAverage < 1 ||
            measured.Samples.Length is < 1 or > SpectrumAdaptiveDarkTable.MaximumSampleCount)
            throw new InvalidDataException("Invalid measured dark acquisition parameters.");
        foreach (float sample in measured.Samples.Span)
            if (!float.IsFinite(sample)) throw new InvalidDataException("Invalid measured dark sample.");
    }

    public void SaveMeasured(string serialNumber, SpectrumMeasuredDark measured, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(measured);
        Validate(measured);
        string fileName = GetFileName(serialNumber);
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(serialNumber);
            writer.Write(measured.DeviceType);
            writer.Write(measured.IntegralTime);
            writer.Write(measured.NumberOfAverage);
            writer.Write(measured.Samples.Length);
            foreach (float sample in measured.Samples.Span) writer.Write(sample);
        }
        payload.Write(SHA256.HashData(payload.GetBuffer().AsSpan(0, (int)payload.Length)));
        Write(fileName, null, payload.ToArray(), cancellationToken);
    }

    public void Save(string serialNumber, SpectrumAdaptiveDarkTable table, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (!table.HasKnownSampleCount)
            throw new ArgumentException("A legacy adaptive dark table has no recorded sample count.", nameof(table));

        Write(GetFileName(serialNumber), table, null, cancellationToken);
    }

    /// <summary>Persists an empty state for this serial number, including when a legacy file exists.</summary>
    public void Clear(string serialNumber) => Write(GetFileName(serialNumber), null, null, CancellationToken.None);

    private static SpectrumAdaptiveDarkTable? Read(FileStream stream)
    {
        using BinaryReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
        try
        {
            ulong signature = reader.ReadUInt64();
            if (signature != FileMagic)
                return ReadRows(reader, signature, SpectrumAdaptiveDarkTable.MaximumSampleCount, hasKnownSampleCount: false);

            if (reader.ReadInt32() != FileVersion)
                throw InvalidFile(stream, "unsupported format version");
            int rowCount = reader.ReadInt32();
            int sampleCount = reader.ReadInt32();
            if (rowCount == 0 && sampleCount == 0 && stream.Position == stream.Length)
                return null;
            if (rowCount <= 0 || sampleCount <= 0 || sampleCount > SpectrumAdaptiveDarkTable.MaximumSampleCount)
                throw InvalidFile(stream, "invalid row or sample count");

            return ReadRows(reader, (ulong)rowCount, sampleCount, hasKnownSampleCount: true);
        }
        catch (EndOfStreamException ex)
        {
            throw InvalidFile(stream, "incomplete data", ex);
        }
    }

    private static SpectrumAdaptiveDarkTable? ReadRows(BinaryReader reader, ulong rowCount, int sampleCount, bool hasKnownSampleCount)
    {
        var stream = (FileStream)reader.BaseStream;
        long rowSize = sizeof(float) * (1 + sampleCount);
        long payloadLength = stream.Length - stream.Position;
        if (rowCount > (ulong)Array.MaxLength || payloadLength % rowSize != 0 || (ulong)(payloadLength / rowSize) != rowCount)
            throw InvalidFile(stream, "file length does not match the row and sample counts");
        if (rowCount == 0)
            return null;
        if (rowCount < 2)
            throw InvalidFile(stream, "at least two integration times are required");

        var times = new float[(int)rowCount];
        var samples = new float[times.Length][];
        for (int row = 0; row < times.Length; row++)
        {
            float time = reader.ReadSingle();
            if (!SpectrumAdaptiveDarkTable.IsNativeIntegrationTime(time) || (row > 0 && time <= times[row - 1]))
                throw InvalidFile(stream, $"invalid integration time in row {row + 1}");
            times[row] = time;

            float[] values = new float[sampleCount];
            for (int sample = 0; sample < values.Length; sample++)
            {
                float value = reader.ReadSingle();
                if (!float.IsFinite(value))
                    throw InvalidFile(stream, $"invalid sample in row {row + 1}");
                values[sample] = value;
            }
            samples[row] = values;
        }
        return new SpectrumAdaptiveDarkTable(times, samples, hasKnownSampleCount);
    }

    private void Write(string fileName, SpectrumAdaptiveDarkTable? table, byte[]? measured, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(storageDirectory);
        string destination = Path.Combine(storageDirectory, fileName);
        string temporaryPath = Path.Combine(storageDirectory, $".{Guid.NewGuid():N}.tmp");
        FileStream temporary = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (temporary)
            {
                using BinaryWriter writer = new(temporary, Encoding.UTF8, leaveOpen: true);
                using var previous = table != null || measured != null ? Open(fileName) : null;
                var existing = ReadMeasuredBlock(previous);
                if ((measured ?? existing) is { } block)
                {
                    writer.Write(FileMagic);
                    writer.Write(MeasuredVersion);
                    writer.Write(block.Length);
                    writer.Write(block);
                }
                if (measured != null)
                {
                    previous?.CopyTo(temporary);
                }
                else
                {
                    int rowCount = table?.RowCount ?? 0;
                    writer.Write(FileMagic);
                    writer.Write(FileVersion);
                    writer.Write(rowCount);
                    writer.Write(table?.StoredSampleCount ?? 0);
                    for (int row = 0; table != null && row < rowCount; row++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.Write(table.GetTime(row));
                        foreach (float sample in table.GetSamples(row))
                            writer.Write(sample);
                    }
                }
                writer.Flush();
                temporary.Flush(flushToDisk: true);
            }

            Promote(temporaryPath, destination, cancellationToken);
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    private static void Promote(string temporaryPath, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(destination))
        {
            try
            {
                File.Move(temporaryPath, destination);
                return;
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another writer created the destination between the check and the move.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        string backup = temporaryPath + ".bak";
        try
        {
            File.Replace(temporaryPath, destination, backup);
        }
        catch
        {
            if (!File.Exists(destination) && File.Exists(backup))
                File.Move(backup, destination);
            throw;
        }
        TryDelete(backup);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup can be retried independently from the committed table.
        }
    }

    private static FileStream? OpenIfPresent(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string GetDirectoryPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string GetDefaultStorageDirectory()
    {
        string directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(directory))
            throw new DirectoryNotFoundException("The LocalApplicationData folder for adaptive dark calibration is unavailable.");
        return Path.Combine(directory, "ColorVision", FolderName);
    }

    private static string GetFileName(string serialNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        if (serialNumber.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || serialNumber is "." or "..")
            throw new ArgumentException("Invalid spectrometer serial number.", nameof(serialNumber));

        int firstDot = serialNumber.IndexOf('.');
        string stem = (firstDot < 0 ? serialNumber : serialNumber[..firstDot]).TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && "123456789¹²³".Contains(stem[3], StringComparison.Ordinal)))
            throw new ArgumentException("Invalid spectrometer serial number.", nameof(serialNumber));

        return serialNumber + ".dat";
    }

    private static InvalidDataException InvalidFile(FileStream stream, string reason, Exception? inner = null) =>
        new($"Invalid spectrum dark calibration '{stream.Name}': {reason}.", inner);
}
