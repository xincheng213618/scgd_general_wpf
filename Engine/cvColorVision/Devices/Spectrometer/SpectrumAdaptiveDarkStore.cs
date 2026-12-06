using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace cvColorVision;

/// <summary>Persists complete adaptive dark tables by spectrometer serial number.</summary>
public sealed class SpectrumAdaptiveDarkStore
{
    private const string FolderName = "Spectrometer";
    private const ulong FileMagic = 0x00004B5241445643; // CVDARK followed by two zero bytes.
    private const int FileVersion = 1;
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

    public SpectrumAdaptiveDarkTable? Load(string serialNumber)
    {
        string fileName = GetFileName(serialNumber);
        using FileStream? stored = OpenIfPresent(Path.Combine(storageDirectory, fileName));
        if (stored != null)
            return Read(stored);

        foreach (string directory in legacyDirectories)
        {
            using FileStream? legacy = OpenIfPresent(Path.Combine(directory, fileName));
            if (legacy != null)
                return Read(legacy);
        }
        return null;
    }

    public void Save(string serialNumber, SpectrumAdaptiveDarkTable table, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (!table.HasKnownSampleCount)
            throw new ArgumentException("A legacy adaptive dark table has no recorded sample count.", nameof(table));

        Write(GetFileName(serialNumber), table, cancellationToken);
    }

    /// <summary>Persists an empty state for this serial number, including when a legacy file exists.</summary>
    public void Clear(string serialNumber) => Write(GetFileName(serialNumber), null, CancellationToken.None);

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

    private void Write(string fileName, SpectrumAdaptiveDarkTable? table, CancellationToken cancellationToken)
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
        new($"Invalid adaptive dark table '{stream.Name}': {reason}.", inner);
}
