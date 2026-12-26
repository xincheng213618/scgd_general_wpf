using ColorVision.UI;
using Conoscope.Core;
using OpenCvSharp;
using System.IO;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeReferencePersistenceTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("Conoscope-ref-").FullName;
    private string ConfigPath => Path.Combine(directory, "test.json");
    private string[] Files => Directory.GetFiles(directory, "*.bin").Order().ToArray();

    public void Dispose()
    {
        foreach (var path in Directory.GetFiles(directory)) File.Delete(path);
        Directory.Delete(directory);
    }

    private Task Run(Action<ConoscopeConfig, ConfigHandler> test) => ConoscopeTestWorkspace.Run(() =>
    {
        ConfigHandler handler = new() { ConfigFilePath = ConfigPath };
        ConfigService.SetInstance(handler);
        test(handler.GetRequiredService<ConoscopeConfig>(), handler);
    });

    private ConoscopeGlobalReferenceStore Reopen()
    {
        ConfigHandler fresh = new() { ConfigFilePath = ConfigPath };
        fresh.LoadConfigs();
        return new(fresh.GetRequiredService<ConoscopeConfig>(), directory);
    }

    private static Mat Plane(float value) => new(2, 3, MatType.CV_32FC1, Scalar.All(value));

    [Fact]
    public Task FailedSecondWriteKeepsTheOldPairAndNeverOverwritesTheConflictingFile() =>
        Run((config, _) =>
        {
            Guid id = Guid.NewGuid();
            using var store = new ConoscopeGlobalReferenceStore(config, directory, () => id);
            using var u = Plane(0.21f);
            using var v = Plane(0.48f);
            store.SaveColorDifferenceReference(u, v, "original");
            var oldU = store.ColorDifferenceReferenceUMat;
            var oldV = store.ColorDifferenceReferenceVMat;
            var disk = File.ReadAllBytes(ConfigPath);
            Assert.Equal(2, Files.Length);

            id = Guid.NewGuid();
            var collision = Path.Combine(directory, $"color-difference-v-{id:N}.bin");
            File.WriteAllText(collision, "keep");
            int changes = 0;
            store.Changed += (_, _) => changes++;
            Assert.Throws<IOException>(() => store.SaveColorDifferenceReference(v, u, "new"));
            Assert.Equal(0, changes);
            Assert.Equal("keep", File.ReadAllText(collision));
            Assert.Equal(3, Files.Length);
            Assert.Equal(disk, File.ReadAllBytes(ConfigPath));
            Assert.Same(oldU, store.ColorDifferenceReferenceUMat);
            Assert.Same(oldV, store.ColorDifferenceReferenceVMat);
            using var restored = Reopen();
            Assert.Equal("original", restored.ColorDifferenceReferenceFileName);
            Assert.Equal(0.21f, restored.ColorDifferenceReferenceUMat!.At<float>(0, 0));
            Assert.Equal(0.48f, restored.ColorDifferenceReferenceVMat!.At<float>(0, 0));
        });

    [Fact]
    public Task ConfigurationFailureDuringSaveOrClearLeavesAllReferencesIntact() =>
        Run((config, handler) =>
        {
            using var store = new ConoscopeGlobalReferenceStore(config, directory);
            using var u = Plane(0.2f);
            using var v = Plane(0.4f);
            using var black = Plane(12f);
            using var white = Plane(80f);
            store.SaveColorDifferenceReference(u, v, "UV");
            store.SaveContrastReference(ContrastReferenceKind.Black, black, "black");
            store.SaveContrastReference(ContrastReferenceKind.White, white, "white");
            var files = Files;
            var disk = File.ReadAllBytes(ConfigPath);
            var old = store.GetContrastReferenceYMat(ContrastReferenceKind.Black);
            int changes = 0;
            store.Changed += (_, _) => changes++;
            handler.ConfigFilePath = Path.Combine(ConfigPath, "unwritable.json");
            Assert.Throws<IOException>(() => store.SaveColorDifferenceReference(v, u, "new"));
            Assert.Throws<IOException>(store.ClearColorDifferenceReference);
            Assert.Throws<IOException>(() => store.SaveContrastReference(ContrastReferenceKind.Black, white, "new"));
            Assert.Throws<IOException>(() => store.ClearContrastReference(ContrastReferenceKind.White));
            Assert.Equal(0, changes);
            Assert.Equal(files, Files);
            Assert.Equal(disk, File.ReadAllBytes(ConfigPath));
            Assert.Same(old, store.GetContrastReferenceYMat(ContrastReferenceKind.Black));
            using var restored = Reopen();
            foreach (var current in new[] { store, restored })
            {
                Assert.True(current.HasColorDifferenceReference);
                Assert.Equal(0.2f, current.ColorDifferenceReferenceUMat!.At<float>(0, 0));
                Assert.Equal(0.4f, current.ColorDifferenceReferenceVMat!.At<float>(0, 0));
                Assert.Equal(12f, current.GetContrastReferenceYMat(ContrastReferenceKind.Black)!.At<float>(0, 0));
                Assert.Equal(80f, current.GetContrastReferenceYMat(ContrastReferenceKind.White)!.At<float>(0, 0));
            }
        });

    [Fact]
    public Task PublishedPlanesOwnTheirPixelsAndRetireOnlyFilesCreatedForTheirSlot() =>
        Run((config, _) =>
        {
            using var source = Plane(5f);
            string legacyPath = Path.Combine(directory, "custom.bin");
            ConoscopeAtomicFile.WriteStream(legacyPath, stream => ConoscopeReferenceMatSerializer.Write(stream, source));
            config.ContrastWhiteReferenceYMatPath = legacyPath;
            using var store = new ConoscopeGlobalReferenceStore(config, directory);
            var legacy = Assert.IsType<Mat>(store.GetContrastReferenceYMat(ContrastReferenceKind.White));
            store.Changed += (_, _) => throw new Exception("broken subscriber");
            int changes = 0;
            store.Changed += (_, _) => changes++;
            store.SaveContrastReference(ContrastReferenceKind.White, source, "new");
            source.Set(0, 0, 99f);
            Assert.True(legacy.IsDisposed);
            var owned = Assert.IsType<Mat>(store.GetContrastReferenceYMat(ContrastReferenceKind.White));
            Assert.Equal(5f, owned.At<float>(0, 0));
            Assert.Equal(2, Files.Length);
            store.SaveContrastReference(ContrastReferenceKind.White, source, "next");
            Assert.True(owned.IsDisposed);
            Assert.Equal(2, Files.Length);
            store.ClearContrastReference(ContrastReferenceKind.White);
            Assert.Equal(legacyPath, Assert.Single(Files));
            Assert.Equal(3, changes);
            Assert.Empty(config.ContrastWhiteReferenceYMatPath);
            using var restored = Reopen();
            Assert.False(restored.HasContrastReference(ContrastReferenceKind.White));
            store.Dispose();
            Assert.Throws<ObjectDisposedException>(() => store.SaveContrastReference(ContrastReferenceKind.White, source, "late"));
        });

    [Fact]
    public void DifferentFileGenerationsCannotBeUsedAsOneColorReference()
    {
        string uPath = Path.Combine(directory, $"color-difference-u-{Guid.NewGuid():N}.bin");
        string vPath = Path.Combine(directory, $"color-difference-v-{Guid.NewGuid():N}.bin");
        using var source = Plane(1f);
        ConoscopeAtomicFile.WriteStream(uPath, stream => ConoscopeReferenceMatSerializer.Write(stream, source));
        ConoscopeAtomicFile.WriteStream(vPath, stream => ConoscopeReferenceMatSerializer.Write(stream, source));
        var config = new ConoscopeConfig();
        config.SetColorDifferenceFiles(uPath, vPath, "mixed");
        using var store = new ConoscopeGlobalReferenceStore(config, directory);
        Assert.False(store.HasColorDifferenceReference);
        Assert.Null(store.ColorDifferenceReferenceUMat);
        Assert.Null(store.ColorDifferenceReferenceVMat);
        Assert.Null(store.ColorDifferenceReferenceFileName);
    }

    [Fact]
    public Task AFailingListenerCannotSplitThePublishedPair() =>
        Run((config, _) =>
        {
            using var store = new ConoscopeGlobalReferenceStore(config, directory);
            using var u = Plane(1f);
            using var v = Plane(2f);
            using var invalid = new Mat(2, 4, MatType.CV_32FC1);
            Assert.Throws<ArgumentException>(() => store.SaveColorDifferenceReference(u, invalid, "mismatch"));
            Assert.Empty(Files);
            config.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(config.ColorDifferenceReferenceUMatPath))
                    throw new InvalidOperationException("test listener");
            };
            Assert.Throws<InvalidOperationException>(() => store.SaveColorDifferenceReference(u, v, "pair"));
            Assert.True(File.Exists(config.ColorDifferenceReferenceUMatPath));
            Assert.True(File.Exists(config.ColorDifferenceReferenceVMatPath));
            Assert.Equal("pair", config.ColorDifferenceReferenceDisplayName);
            using var restored = Reopen();
            Assert.True(store.HasColorDifferenceReference);
            Assert.True(restored.HasColorDifferenceReference);
            Assert.Equal(2f, restored.ColorDifferenceReferenceVMat!.At<float>(1, 1));
        });
}
