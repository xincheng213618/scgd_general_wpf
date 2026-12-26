#pragma warning disable CA1707
using cvColorVision;
using System.IO;

namespace Spectrum.Tests;

public sealed class SpectrumAdaptiveDarkStoreTests
{
    [Fact]
    public void PluginDarkTableUsesMeasuredSamplesAndClearsBothSourcesOnlyAfterSaving()
    {
        using var files = new StoreFiles();
        var store = files.Open();
        const string serial = "test-device";
        var session = new SpectrumMeasurementSession
        {
            MeasuredDark = new([8, 12, 0, 0], 2, "Zero", 37.2f, 5),
            AdaptiveDarkTable = CaptureTable(4),
            Dark = new([19, -19], 2, "Adaptive", 15, 1)
        };
        store.SaveMeasured(serial, new(0, 37.2f, 5, new float[] { 8, 12 }));
        store.Save(serial, session.AdaptiveDarkTable);
        var snapshot = session.GetDarkTable(serial);
        Assert.Equal(37.2f, snapshot.Measured.IntegralTime);
        Assert.Equal(5, snapshot.Measured.Average);
        Assert.Equal(2, snapshot.Measured.SampleCount);
        Assert.Equal([10f, 20f], snapshot.Table!.GetRows().Select(row => row.IntegrationTimeMs));
        using (File.Open(files.StoredPath(serial), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => session.ClearDarkTable(serial, snapshot, store));
        Assert.Equal(snapshot, session.GetDarkTable(serial));
        Assert.Equal(15, session.Dark.IntegralTime);

        session.ClearDarkTable(serial, snapshot, store);
        Assert.Null(store.LoadMeasured(serial));
        Assert.Null(store.Load(serial));
        Assert.Null(session.AdaptiveDarkTable);
        Assert.Null(session.MeasuredDark.KnownDarkCount);
        Assert.Null(session.Dark.KnownDarkCount);
        Assert.All(session.Dark.Values, value => Assert.Equal(0, value));
    }

    [Fact]
    public void PluginClearRejectsReconnectedOrRecalibratedDevicesAndKeepsAnonymousDataOffDisk()
    {
        using var files = new StoreFiles();
        var store = files.Open();
        var session = new SpectrumMeasurementSession { MeasuredDark = new([3], 1, "Zero", 10, 1) };
        var snapshot = session.GetDarkTable(null);
        var reconnected = new SpectrumMeasurementSession { MeasuredDark = session.MeasuredDark };
        Assert.Throws<InvalidOperationException>(() => reconnected.ClearDarkTable(null, snapshot, store));
        session.MeasuredDark = new([4], 1, "Zero", 10, 1);
        Assert.Throws<InvalidOperationException>(() => session.ClearDarkTable(null, snapshot, store));
        Assert.Equal(4, session.MeasuredDark.Values[0]);
        session.ClearDarkTable(null, session.GetDarkTable(null), store);
        Assert.Null(session.MeasuredDark.KnownDarkCount);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(files.StoredPath("Unknown"))!));
    }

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
    public async Task ConcurrentMeasuredAndAdaptiveSavesKeepBothUpdatesForTheSameSerial()
    {
        using var files = new StoreFiles();
        var measured = new SpectrumMeasuredDark(0, 19, 10, new float[] { 10, 20 });
        var table = CaptureTable(5);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task WriteAsync(Action<SpectrumAdaptiveDarkStore> save)
        {
            var store = files.Open();
            await start.Task;
            save(store);
        }
        var one = WriteAsync(store => store.SaveMeasured("device", measured));
        var two = WriteAsync(store => store.Save("device", table));
        start.SetResult();
        await Task.WhenAll(one, two);

        var reopened = files.Open();
        Assert.Equal([10f, 20f], reopened.LoadMeasured("device")!.Samples.ToArray());
        float[] samples = new float[2];
        Assert.Equal(1, reopened.Load("device")!.Read(15, samples, out _));
        Assert.Equal([20f, -20f], samples);
    }

    [Fact]
    public void NewMeasuredCalibrationDoesNotEmbedAnInvalidFileAsATable()
    {
        using var files = new StoreFiles();
        File.WriteAllBytes(files.StoredPath("device"), "invalid file"u8.ToArray());
        var store = files.Open();
        store.SaveMeasured("device", new(0, 19, 10, new float[] { 10, 20 }));
        Assert.Null(store.Load("device"));
        Assert.Equal([10f, 20f], store.LoadMeasured("device")!.Samples.ToArray());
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
        float[] destination = [999, 999, 999];
        Assert.Equal(1, table.Read(15, destination, out int count));
        Assert.Equal(2, count);
        Assert.Equal([18.5f, -18.5f, 0f], destination);
        Assert.Null(files.Open().Load("光谱仪-α02"));
    }

    [Theory]
    [InlineData("invalid signature")]
    [InlineData("truncated")]
    [InlineData("single row")]
    [InlineData("duplicate time")]
    [InlineData("nonfinite sample")]
    public void Load_RejectsIncompleteOrInvalidAdaptiveTables(string fault)
    {
        using var files = new StoreFiles();
        using (var writer = new BinaryWriter(File.Create(files.StoredPath("device"))))
        {
            writer.Write(fault == "invalid signature" ? "BROKEN\0\0"u8 : "CVDARK\0\0"u8);
            writer.Write(1); // Version
            writer.Write(fault == "single row" ? 1 : 2);
            writer.Write(1); // Valid samples per row
            writer.Write(10f);
            writer.Write(fault == "nonfinite sample" ? float.NaN : 1f);
            if (fault != "single row")
            {
                writer.Write(fault == "duplicate time" ? 10f : 20f);
                if (fault != "truncated") writer.Write(2f);
            }
        }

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
        internal SpectrumAdaptiveDarkStore Open() => new(root.FullName);
        internal string StoredPath(string serial) => Path.Combine(root.FullName, serial + ".dat");

        public void Dispose()
        {
            foreach (FileInfo file in root.EnumerateFiles())
                file.Delete();
            root.Delete();
        }
    }
}
