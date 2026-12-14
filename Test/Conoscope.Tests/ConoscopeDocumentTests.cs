using ColorVision.FileIO;
using Conoscope.ApplicationServices.Preprocess;
using Conoscope.Core;
using Conoscope.Processing.Preprocess;
using log4net;
using System.Diagnostics;
using System.IO;
using Xunit.Abstractions;

namespace Conoscope.Tests;

public sealed class ConoscopeDocumentTests
{
    private readonly ITestOutputHelper output;

    public ConoscopeDocumentTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    private static readonly ConoscopePreprocessOptions NoPreprocess = new(
        ClampNonPositiveXyz: false,
        PositiveFloor: 0.000001f,
        DustRemovalEnabled: false,
        new DustRemovalOptions(DustRemovalMode.DarkSpot, 12, 1, 500, 3),
        new ImageFilterOptions(ImageFilterType.None, 1, 1, 1, 1, 1));

    [Fact]
    public async Task SelectionAcceptsDeferredChannelsButRejectsReloadAndSameNameReplacement()
    {
        string path = Path.Combine(Path.GetTempPath(), $"conoscope-selection-{Guid.NewGuid():N}.cvcie");
        try
        {
            WriteSample(path, 0);
            using var document = new ConoscopeDocument(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
            ConoscopeMeasurementSelection Capture() =>
                new(new("VA60", new(1, 1), 60, 1), new(document.X, document.Y, document.Z));
            ConoscopeMeasurementSelection? firstDisplay = null;
            document.Changed += (_, e) =>
            {
                if (e.Kind == ConoscopeDocumentChangeKind.InitialDisplayReady) firstDisplay ??= Capture();
            };
            await document.OpenAsync(path, null, NoPreprocess, false);
            Assert.True(document.HasXyzData);
            Assert.True(firstDisplay!.Value.Matches(Capture(), ExportChannel.Y));
            var previous = document.Y!;
            Assert.True(document.Reload(NoPreprocess));
            Assert.True(previous.IsDisposed);
            Assert.False(firstDisplay.Value.Matches(Capture(), ExportChannel.Y));

            var reloaded = Capture();
            WriteSample(path, 1000);
            await document.OpenAsync(path, null, NoPreprocess, false);
            Assert.Equal(1200, document.Y!.At<float>(0, 0));
            Assert.False(reloaded.Matches(Capture(), ExportChannel.Y));
            Assert.False(reloaded.Matches(Capture(), ExportChannel.X));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1u, 3)]
    [InlineData(2u, 3)]
    [InlineData(3u, 3)]
    [InlineData(2u, 4)]
    public async Task PublishesYBeforeDeferredXzAndOwnsTheFinalMats(uint version, int channels)
    {
        string directory = CreateSampleDirectory();
        string filePath = Path.Combine(directory, "staged.cvcie");
        WriteSample(filePath, offset: 0, version, channels);

        try
        {
            using ConoscopeDocument document = new(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
            List<(ConoscopeDocumentChangeKind Kind, bool HasY, bool HasXyz)> changes = [];
            bool releasedAfterY = false;
            document.Changed += (_, args) =>
            {
                changes.Add((args.Kind, document.HasDisplayData, document.HasXyzData));
                if (args.Kind == ConoscopeDocumentChangeKind.InitialDisplayReady)
                {
                    using FileStream file = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
                    releasedAfterY = true;
                }
            };

            await document.OpenAsync(filePath, exposureSummary: null, NoPreprocess, applyPreprocess: false);

            Assert.Equal(
                [
                    (ConoscopeDocumentChangeKind.InitialDisplayReady, true, false),
                    (ConoscopeDocumentChangeKind.DeferredChannelsReady, true, true)
                ],
                changes);
            Assert.True(document.HasXyzData);
            Assert.True(releasedAfterY);
            Assert.Equal(filePath, document.FileName);
            Assert.Equal(100f, document.X!.At<float>(0, 0));
            Assert.Equal(200f, document.Y!.At<float>(0, 0));
            Assert.Equal(300f, document.Z!.At<float>(0, 0));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CenterReferenceFollowsPublishedXyzAndIsAbsentWhileOnlyYIsAvailable()
    {
        string directory = CreateSampleDirectory();
        try
        {
            using ConoscopeDocument document = new(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
            List<ConoscopeUvReference?> initial = [];
            document.Changed += (_, args) =>
            {
                if (args.Kind == ConoscopeDocumentChangeKind.InitialDisplayReady) initial.Add(document.GetCenterReference());
            };
            foreach (int offset in new[] { 0, 1000 })
            {
                string path = Path.Combine(directory, $"center-{offset}.cvcie");
                WriteSample(path, offset);
                await document.OpenAsync(path, null, NoPreprocess, applyPreprocess: false);

                // The whole 2x2 fixture is in the disc. Average each pixel's u′v′, not the XYZ means.
                var pixels = Enumerable.Range(offset, 4);
                double u = pixels.Average(i => 4d * (100 + i) / (4000 + 19 * i));
                double v = pixels.Average(i => 9d * (200 + i) / (4000 + 19 * i));
                Assert.Equal(new ConoscopeUvReference(u, v), document.GetCenterReference());
            }
            Assert.Equal(2, initial.Count);
            Assert.All(initial, value => Assert.Null(value));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task DeferredFailureKeepsYAndRetryReloadsAllChannelsFromRepairedFile()
    {
        string directory = CreateSampleDirectory();
        string filePath = Path.Combine(directory, "retry.cvcie");
        WriteSample(filePath, offset: 0);
        try
        {
            using ConoscopeDocument document = new(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
            bool damageSource = true;
            List<(bool Loading, bool Retry)> states = [];
            document.LoadStateChanged += (_, _) => states.Add((document.IsLoading, document.CanRetryLoad));
            document.Changed += (_, args) =>
            {
                if (damageSource && args.Kind == ConoscopeDocumentChangeKind.InitialDisplayReady)
                {
                    damageSource = false;
                    File.WriteAllBytes(filePath, []);
                }
            };
            await document.OpenAsync(filePath, "original exposure", NoPreprocess, false);
            Assert.NotNull(document.LoadError);
            Assert.True(document.CanRetryLoad);
            Assert.False(document.IsLoading);
            Assert.True(document.HasDisplayData);
            Assert.False(document.HasXyzData);
            Assert.Equal(200f, document.Y!.At<float>(0, 0));

            WriteSample(filePath, offset: 1000);
            await document.RetryLoadAsync();
            Assert.Null(document.LoadError);
            Assert.False(document.IsLoading);
            Assert.False(document.CanRetryLoad);
            Assert.True(document.HasXyzData);
            Assert.Equal(1100f, document.X!.At<float>(0, 0));
            Assert.Equal(1200f, document.Y!.At<float>(0, 0));
            Assert.Equal(1300f, document.Z!.At<float>(0, 0));
            Assert.Equal("original exposure", document.ExposureSummary);
            Assert.Contains((true, false), states);
            Assert.Contains((false, true), states);
            Assert.Equal((false, false), states[^1]);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(3, true)]
    public async Task SameLengthSourceChangeAfterYDoesNotPublishMixedXyz(int channels, bool rewriteInPlace)
    {
        string directory = CreateSampleDirectory();
        string filePath = Path.Combine(directory, "staged.cvcie");
        string replacement = Path.Combine(directory, "replacement.cvcie");
        try
        {
            WriteSample(filePath, offset: 0, channels: channels);
            WriteSample(replacement, offset: 1000, channels: channels);
            DateTime originalWriteTime = File.GetLastWriteTimeUtc(filePath);
            DateTime originalCreationTime = File.GetCreationTimeUtc(filePath);
            File.SetCreationTimeUtc(replacement, originalCreationTime);
            File.SetLastWriteTimeUtc(replacement, originalWriteTime);
            Assert.Equal(new FileInfo(filePath).Length, new FileInfo(replacement).Length);

            using ConoscopeDocument document = new(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
            List<ConoscopeDocumentChangeKind> changes = [];
            ConoscopeDocumentLoadFailedEventArgs? failure = null;
            bool sameMetadataAfterChange = false;
            document.LoadFailed += (_, args) => failure = args;
            document.Changed += (_, args) =>
            {
                changes.Add(args.Kind);
                if (changes.Count != 1 || args.Kind != ConoscopeDocumentChangeKind.InitialDisplayReady) return;
                if (rewriteInPlace)
                {
                    File.WriteAllBytes(filePath, File.ReadAllBytes(replacement));
                    File.SetLastWriteTimeUtc(filePath, originalWriteTime);
                }
                else File.Move(replacement, filePath, overwrite: true);
                sameMetadataAfterChange = File.GetLastWriteTimeUtc(filePath) == originalWriteTime
                    && File.GetCreationTimeUtc(filePath) == originalCreationTime;
            };

            await document.OpenAsync(filePath, exposureSummary: null, NoPreprocess, applyPreprocess: false);

            Assert.True(sameMetadataAfterChange);
            Assert.Equal([ConoscopeDocumentChangeKind.InitialDisplayReady], changes);
            Assert.NotNull(failure);
            Assert.True(failure.InitialDisplayCompleted);
            Assert.Same(failure.Exception, document.LoadError);
            Assert.IsType<IOException>(failure.Exception);
            Assert.Equal(string.Format(global::Conoscope.Properties.Resources.CvcieFileChanged, filePath), failure.Exception.Message);
            Assert.False(document.IsLoading);
            Assert.True(document.CanRetryLoad);
            Assert.True(document.HasDisplayData);
            Assert.False(document.HasXyzData);
            Assert.Null(document.X);
            Assert.Equal(200f, document.Y!.At<float>(0, 0));
            Assert.Null(document.Z);
            using (File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.None)) { }

            await document.RetryLoadAsync();

            Assert.Null(document.LoadError);
            Assert.True(document.HasXyzData);
            Assert.Equal(ConoscopeDocumentChangeKind.DeferredChannelsReady, changes[^1]);
            Assert.Equal(1100f, document.X!.At<float>(0, 0));
            Assert.Equal(1200f, document.Y!.At<float>(0, 0));
            Assert.Equal(1300f, document.Z!.At<float>(0, 0));
            using (File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.None)) { }
        }
        finally
        {
            File.Delete(filePath);
            File.Delete(replacement);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task NewerOpenRequestWinsAndCanceledDataIsNeverPublished()
    {
        string directory = CreateSampleDirectory();
        string firstPath = Path.Combine(directory, "first.cvcie");
        string secondPath = Path.Combine(directory, "second.cvcie");
        WriteSample(firstPath, offset: 0);
        WriteSample(secondPath, offset: 1000);

        try
        {
            using ConoscopeDocument document = new(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
            List<string> publishedFiles = [];
            document.Changed += (_, _) => publishedFiles.Add(document.FileName);

            Task first = document.OpenAsync(firstPath, exposureSummary: null, NoPreprocess, applyPreprocess: false);
            Task second = document.OpenAsync(secondPath, exposureSummary: null, NoPreprocess, applyPreprocess: false);
            await Task.WhenAll(first, second);

            Assert.NotEmpty(publishedFiles);
            Assert.All(publishedFiles, path => Assert.Equal(secondPath, path));
            Assert.Equal(1100f, document.X!.At<float>(0, 0));
            Assert.Equal(1200f, document.Y!.At<float>(0, 0));
            Assert.Equal(1300f, document.Z!.At<float>(0, 0));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ObserverFailureDoesNotInterruptStagedLoading()
    {
        string directory = CreateSampleDirectory();
        string filePath = Path.Combine(directory, "observer.cvcie");
        WriteSample(filePath, offset: 0);

        try
        {
            using ConoscopeDocument document = new(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
            document.Changed += (_, _) => throw new InvalidOperationException("simulated presentation failure");

            await document.OpenAsync(filePath, exposureSummary: null, NoPreprocess, applyPreprocess: false);

            Assert.True(document.HasXyzData);
            Assert.Equal(filePath, document.FileName);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FailedOpenDoesNotPublishCandidateMetadataOrData()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.cvcie");
        using ConoscopeDocument document = new(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
        Exception? reportedException = null;
        document.LoadFailed += (_, args) => reportedException = args.Exception;

        await document.OpenAsync(missingPath, "candidate exposure", NoPreprocess, applyPreprocess: false);

        Assert.NotNull(reportedException);
        Assert.Equal(string.Empty, document.FileName);
        Assert.Null(document.ExposureSummary);
        Assert.False(document.HasDisplayData);
        Assert.False(document.HasXyzData);
    }

    [Fact]
    public async Task OpensConfiguredRealWorldSampleThroughStagedDocumentOwner()
    {
        string? filePath = Environment.GetEnvironmentVariable("CONOSCOPE_REAL_SAMPLE");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        Assert.True(File.Exists(filePath), $"Configured CVCIE sample does not exist: {filePath}");
        using ConoscopeDocument document = new(LogManager.GetLogger(typeof(ConoscopeDocumentTests)));
        Stopwatch stopwatch = Stopwatch.StartNew();
        double initialDisplayMilliseconds = 0;
        List<ConoscopeDocumentChangeKind> changes = [];
        document.Changed += (_, args) =>
        {
            changes.Add(args.Kind);
            if (args.Kind == ConoscopeDocumentChangeKind.InitialDisplayReady)
            {
                initialDisplayMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
            }
        };

        await document.OpenAsync(filePath, exposureSummary: null, NoPreprocess, applyPreprocess: false);

        Assert.Equal(
            [ConoscopeDocumentChangeKind.InitialDisplayReady, ConoscopeDocumentChangeKind.DeferredChannelsReady],
            changes);
        Assert.True(document.HasXyzData);
        Assert.Equal(document.X!.Size(), document.Y!.Size());
        Assert.Equal(document.Y.Size(), document.Z!.Size());
        output.WriteLine(
            "Staged document: {0}x{1}, Y-ready={2:F0} ms, XYZ-ready={3:F0} ms, peak working set={4:N0} bytes",
            document.Y.Cols,
            document.Y.Rows,
            initialDisplayMilliseconds,
            stopwatch.Elapsed.TotalMilliseconds,
            Process.GetCurrentProcess().PeakWorkingSet64);
    }

    private static string CreateSampleDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"conoscope-document-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    internal static void WriteSample(string filePath, float offset, uint version = 2, int channels = 3)
    {
        float[] values = Enumerable.Range(0, 4 * channels)
            .Select(index => offset + (index / 4 + 1) * 100 + index % 4)
            .ToArray();
        using CVCIEFile source = new()
        {
            Version = version,
            FileExtType = CVType.CIE,
            Rows = 2,
            Cols = 2,
            Bpp = 32,
            Channels = channels,
            Exp = Enumerable.Range(1, channels).Select(index => 10f * index).ToArray(),
            Data = values.SelectMany(BitConverter.GetBytes).ToArray()
        };

        Assert.True(CVFileUtil.WriteCIEFile(filePath, source));
    }
}
