#pragma warning disable CA1707
using cvColorVision;
using System.IO;

namespace Spectrum.Tests;

public sealed class SpectrumAdaptiveDarkStoreTests
{
    [Fact]
    public void MeasuredAndAdaptiveUpdates_PreserveTheOtherCalibrationForTheSameSerial()
    {
        using var files = new StoreFiles();
        const string serial = "光谱仪-α01";
        var store = files.Open();
        store.Save(serial, CaptureTable(1f));
        string path = files.StoredPath(serial);
        byte[] originalTable = File.ReadAllBytes(path);
        Assert.Null(store.LoadMeasured(serial));
        var samples = Enumerable.Range(0, 2048).Select(i => i + 0.5f).ToArray();
        var measured = new SpectrumMeasuredDark(0, 19, 10, samples);
        store.SaveMeasured(serial, measured);
        Assert.True(File.ReadAllBytes(path).AsSpan().EndsWith(originalTable));
        Assert.Equal(samples, files.Open().LoadMeasured(serial)!.Samples.ToArray());

        // The standalone plugin only knows about the table API.
        files.Open().Save(serial, CaptureTable(5f));
        Assert.Equal(samples, files.Open().LoadMeasured(serial)!.Samples.ToArray());
        files.Open().SaveMeasured(serial, measured with { IntegralTime = 25 });
        Assert.Equal(25, store.LoadMeasured(serial)!.IntegralTime);
        float[] values = new float[2];
        Assert.Equal(1, store.Load(serial)!.Read(15, values, out _));
        Assert.Equal([20, -20], values);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!)));
        store.Clear(serial);
        Assert.Null(files.Open().LoadMeasured(serial));
        Assert.Null(files.Open().Load(serial));
    }

    [Fact]
    public void MeasuredUpdate_KeepsLegacySourceAndDoesNotInventASampleCountForItsTable()
    {
        using var files = new StoreFiles();
        string path = files.WriteLegacy("old", [10, 20]);
        byte[] original = File.ReadAllBytes(path);
        files.Open().SaveMeasured("old", new(0, 19, 10, new float[] { 50, 51 }));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(files.Open().Load("old")!.HasKnownSampleCount);
        Assert.Equal([50f, 51f], files.Open().LoadMeasured("old")!.Samples.ToArray());
        files.Open().Clear("old");
        Assert.Null(files.Open().LoadMeasured("old"));
        Assert.Null(files.Open().Load("old"));
    }

    [Fact]
    public void InvalidOrCanceledMeasuredUpdate_PreservesBothCalibrations()
    {
        using var files = new StoreFiles();
        var store = files.Open();
        var measured = new SpectrumMeasuredDark(0, 19, 10, new float[] { 10, 20 });
        store.SaveMeasured("device", measured);
        store.Save("device", CaptureTable(1));
        byte[] initial = File.ReadAllBytes(files.StoredPath("device"));
        foreach (var invalid in new[] { measured with { Samples = new float[2049] }, measured with { Samples = ReadOnlyMemory<float>.Empty },
            measured with { Samples = new float[] { float.NaN } }, measured with { IntegralTime = 0 }, measured with { NumberOfAverage = 0 } })
            Assert.Throws<InvalidDataException>(() => store.SaveMeasured("device", invalid));
        Assert.Throws<OperationCanceledException>(() => store.SaveMeasured("device", measured, new CancellationToken(true)));
        Assert.Equal(initial, File.ReadAllBytes(files.StoredPath("device")));
    }

    [Fact]
    public void NewStore_ReloadsActualSampleCountByUnicodeSerialNumber()
    {
        using var files = new StoreFiles();
        const string serial = "光谱仪-α01";
        Assert.Null(files.Open().Load(serial));
        files.Open().Save(serial, CaptureTable(3.5f));

        SpectrumAdaptiveDarkTable table = Assert.IsType<SpectrumAdaptiveDarkTable>(files.Open().Load(serial));
        Assert.True(table.HasKnownSampleCount);
        float[] destination = [999, 999, 999];
        Assert.Equal(1, table.Read(15, destination, out int count));
        Assert.Equal(2, count);
        Assert.Equal([18.5f, -18.5f, 0f], destination);
        Assert.Null(files.Open().Load("光谱仪-α02"));
    }

    [Fact]
    public void LegacyTable_RemainsReadableUntilClearedOrReplaced()
    {
        using var files = new StoreFiles();
        string legacyPath = files.WriteLegacy("old-device", [10, 20]);
        SpectrumAdaptiveDarkTable legacy = Assert.IsType<SpectrumAdaptiveDarkTable>(files.Open().Load("old-device"));
        Assert.False(legacy.HasKnownSampleCount);
        float[] samples = new float[2048];
        Assert.Equal(1, legacy.Read(15, samples, out int count));
        Assert.Equal(2048, count);
        Assert.Equal(15f, samples[0]);
        Assert.Equal(-15f, samples[1]);

        files.Open().Clear("old-device");
        Assert.True(File.Exists(legacyPath));
        Assert.Null(files.Open().Load("old-device"));

        files.Open().Save("old-device", CaptureTable(5));
        Assert.True(Assert.IsType<SpectrumAdaptiveDarkTable>(files.Open().Load("old-device")).HasKnownSampleCount);
        Assert.True(File.Exists(legacyPath));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("single row")]
    [InlineData("duplicate time")]
    [InlineData("nonfinite sample")]
    public void Load_RejectsIncompleteOrInvalidLegacyTables(string fault)
    {
        using var files = new StoreFiles();
        float[] times = fault switch
        {
            "single row" => [10],
            "duplicate time" => [10, 10],
            _ => [10, 20],
        };
        string path = files.WriteLegacy("old-device", times, fault == "nonfinite sample");
        if (fault == "truncated")
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
            stream.SetLength(stream.Length - sizeof(float));
        }

        Assert.Throws<InvalidDataException>(() => files.Open().Load("old-device"));
    }

    [Fact]
    public void Load_ReportsCorruptCanonicalFileWithLegacyFallbackPresent()
    {
        using var files = new StoreFiles();
        files.WriteLegacy("device", [10, 20]);
        files.Open().Save("device", CaptureTable(0f));
        File.WriteAllBytes(files.StoredPath("device"), [1, 2, 3]);

        Assert.Throws<InvalidDataException>(() => files.Open().Load("device"));
    }

    [Fact]
    public void Save_FailedPromotionOrCancellationPreservesPreviousFile()
    {
        using var files = new StoreFiles();
        var store = files.Open();
        store.Save("device", CaptureTable(0f));
        string path = files.StoredPath("device");
        byte[] original = File.ReadAllBytes(path);
        using (FileStream locked = new(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => store.Save("device", CaptureTable(1f)));

        Assert.ThrowsAny<OperationCanceledException>(() => store.Save("device", CaptureTable(2f), new CancellationToken(true)));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void Save_ReplacesFileWhileAnExistingReaderKeepsItsSnapshot()
    {
        using var files = new StoreFiles();
        var store = files.Open();
        store.Save("device", CaptureTable(0f));
        string path = files.StoredPath("device");
        byte[] original = File.ReadAllBytes(path);
        using FileStream reader = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        store.Save("device", CaptureTable(1f));

        byte[] snapshot = new byte[original.Length];
        reader.ReadExactly(snapshot);
        Assert.Equal(original, snapshot);
        SpectrumAdaptiveDarkTable replacement = Assert.IsType<SpectrumAdaptiveDarkTable>(files.Open().Load("device"));
        float[] destination = new float[2];
        Assert.Equal(1, replacement.Read(10, destination, out int count));
        Assert.Equal(2, count);
        Assert.Equal([11f, -11f], destination);
    }

    [Theory]
    [InlineData("../device")]
    [InlineData("device:other")]
    [InlineData("COM1.port")]
    public void Store_RejectsUnsafeSerialNumber(string serial)
    {
        using var files = new StoreFiles();
        var store = files.Open();

        Assert.Throws<ArgumentException>(() => store.Load(serial));
        Assert.Throws<ArgumentException>(() => store.Clear(serial));
    }

    private static SpectrumAdaptiveDarkTable CaptureTable(float offset)
    {
        int result = SpectrumAdaptiveDarkTable.Capture(10, 10, 1, 1,
            (float time, int _, float[] values, out int count) =>
            {
                values[0] = time + offset;
                values[1] = -values[0];
                count = 2;
                return 1;
            }, out var table);
        Assert.Equal(1, result);
        return Assert.IsType<SpectrumAdaptiveDarkTable>(table);
    }

    private sealed class StoreFiles : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("cv-spectrum-adaptive-dark-");
        private string StorageDirectory => Path.Combine(root.FullName, "managed");
        private string LegacyDirectory => Path.Combine(root.FullName, "legacy");
        private string OlderDirectory => Path.Combine(root.FullName, "older");

        internal SpectrumAdaptiveDarkStore Open() => new(StorageDirectory, LegacyDirectory, OlderDirectory);
        internal string StoredPath(string serial) => Path.Combine(StorageDirectory, serial + ".dat");

        internal string WriteLegacy(string serial, float[] times, bool nonfinite = false)
        {
            Directory.CreateDirectory(OlderDirectory);
            string path = Path.Combine(OlderDirectory, serial + ".dat");
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write((ulong)times.Length);
            foreach (float time in times)
            {
                writer.Write(time);
                writer.Write(nonfinite ? float.NaN : time);
                writer.Write(-time);
                for (int point = 2; point < 2048; point++)
                    writer.Write(0f);
            }
            return path;
        }

        public void Dispose()
        {
            foreach (DirectoryInfo directory in root.EnumerateDirectories())
            {
                foreach (FileInfo file in directory.EnumerateFiles())
                    file.Delete();
                directory.Delete();
            }
            root.Delete();
        }
    }
}
