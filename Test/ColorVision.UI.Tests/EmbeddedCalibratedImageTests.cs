using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.POI;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Rasterized;
using ColorVision.ImageEditor.Layers;
using ColorVision.ImageEditor.Tif;
using ColorVision.Algorithms;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

/// <summary>Protects the format-neutral sample binding and content invalidation boundary.</summary>
public sealed class EmbeddedCalibratedImageTests
{
    [Fact]
    public async Task StripeMtfAndReviewReadTheSameCalibratedYWhileTheDisplayedRgbHasDifferentContrast()
    {
        var previous = ConfigService.Instance;
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            // Only red has stripes. G and B stay constant.
            const int width = 17, height = 4;
            var raw = new byte[width * height * 3];
            for (int pixel = 0; pixel < width * height; pixel++)
            {
                raw[3 * pixel] = pixel % width % 4 is 1 or 2 ? (byte)140 : (byte)20;
                raw[3 * pixel + 1] = raw[3 * pixel + 2] = 100;
            }
            var pixels = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, raw, width * 3);
            pixels.Freeze();
            var matrix = new ColorCalibrationSnapshot
            {
                Width = width, Height = height, RawBpp = 8, Channels = 3, TransformKind = 0,
                Coefficients = [0, 1, 0, .25, 0, 0, 0, 0, 1], Exposure = [1, 1, 1]
            };
            await WpfTestHost.Invoke(() => Publish(view, new(pixels, Parameters(pixels, matrix, 3), "stripes.png")));
            await WpfTestHost.Invoke(async () =>
            {
                var options = new StripeMtfParameters { Pattern = StripeMtfPattern.Horizontal, PercentageDisplay = true };
                IReadOnlyList<AnalysisWorkbenchMetric>? metrics = null;
                string summary = "";
                await StripeMtfImageViewRunner.RunCurrentAsync(view.EditorContext, options, (text, _, _, values) => { summary = text; metrics = values; });
                Assert.True(metrics != null, summary);
                Assert.Equal(75, Assert.Single(metrics).Value);
                var image = view.EditorContext.ProcessingContext;
                var row = new StripeMtfRow("P1", null, 75, 1, 0, width - 1, height);
                var curve = await row.ReadAsync(new(image, TransientRoiSelectionSession.CaptureSourceScope(image)!), options,
                    new(true, false, OpenCvSharp.ColorConversionCodes.RGB2GRAY), default);
                Assert.Equal(1, curve.X[0]);
                Assert.Equal(5, Assert.Single(curve.Lines).Values.Min());
                Assert.Equal(35, Assert.Single(curve.Lines).Values.Max());
                Assert.Contains("75", curve.Value);
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); TestEnvironment.SetConfig(previous); }
    }

    [Theory]
    [InlineData(8, 1, "png")]
    [InlineData(16, 3, "png")]
    [InlineData(16, 1, "tif")]
    [InlineData(8, 3, "tif")]
    public async Task FileRoundTripKeepsDisplaySamplesAndOriginalMeasurementProfiles(int bits, int channels, string extension)
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        string path = Path.Combine(Path.GetTempPath(), $"cv-embedded-profile-{Guid.NewGuid():N}.{extension}");
        try
        {
            BitmapSource pixels = CreatePixels(bits, channels);
            if (bits == 16)
            {
                ushort[] samples = channels == 1 ? [100, 400, 700, 1000]
                    : [100, 200, 300, 400, 500, 600, 700, 800, 900, 1000, 1100, 1200];
                pixels = BitmapSource.Create(2, 2, 96, 96, pixels.Format, null, samples, 2 * channels * sizeof(ushort));
                pixels.Freeze();
            }
            var snapshot = new ColorCalibrationSnapshot
            {
                Width = 2, Height = 2, RawBpp = bits, Channels = channels, TransformKind = channels == 1 ? 2 : 0,
                Coefficients = [2, 0, 0, 0, 3, 0, 0, 0, 4], Exposure = [1, 1, 1]
            };
            string expectedHash = ColorVisionPixelBinding.ComputeSha256(pixels);
            CalibratedImageExport.Save(pixels, Parameters(pixels, snapshot, channels), path);
            await WpfTestHost.Invoke(() => { view.OpenImage(path); return view.ImageOpenCompletion; });
            var sources = WpfTestHost.Invoke(() => Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!));
            using IImageProfileMeasurementSource profile = await Task.Run(() => sources.Open(default));
            double Sample(int pixel, int channel) => bits == 16 ? 100 + pixel * 300 + channel * 100 : (pixel + 1) * 10 + channel * 2;
            Assert.Equal(channels == 1 ? new[] { "Gray", "CIE Y" } : new[] { "B", "G", "R", "CIE X", "CIE Y", "CIE Z", "CIE x", "CIE y" }, profile.ChannelNames);
            for (int pixel = 0; pixel < 4; pixel++)
            {
                int x = pixel % 2, y = pixel / 2;
                for (int c = 0; c < channels; c++)
                    Assert.Equal(Sample(pixel, channels == 1 ? 0 : 2 - c), profile.Read(x, y, c));
                CvcieProbeResult probe = Assert.IsType<CvcieProbeResult>(await WpfTestHost.Invoke(() =>
                    Assert.IsAssignableFrom<CalibratedImageCapability>(view.ImageContentCapability)
                        .CalculateProbeAsync(new(x, y, 1, 1, PoiMeasurementShape.Point), default).AsTask()));
                PoiMeasurementResult poi = probe.Measurement;
                Assert.Equal(Sample(pixel, channels == 1 ? 0 : 1) * (channels == 1 ? 2 : 3), poi.Y);
                Assert.Equal(poi.Y, profile.Read(x, y, channels == 1 ? 1 : 4));
                if (channels == 3)
                {
                    Assert.Equal(Sample(pixel, 0) * 2, poi.X);
                    Assert.Equal(Sample(pixel, 2) * 4, poi.Z);
                    Assert.Equal(poi.X, profile.Read(x, y, 3));
                    Assert.Equal(poi.Z, profile.Read(x, y, 5));
                }
            }
            await WpfTestHost.Invoke(async () =>
            {
                var layers = ((IReadOnlyList<ImageLayerDescriptor>)view.ComboBoxLayers.ItemsSource).ToArray();
                Assert.Equal(extension.ToUpperInvariant() + "+", view.SelectedLayer?.DisplayName);
                Assert.Contains(channels == 1 ? "CIE Y" : "CIE XYZ", Assert.IsType<string>(view.ComboBoxLayers.ToolTip));
                await SelectFileLayer(view, layers.Single(l => l.Id == "cie-y"));
                // The profile must read original XYZ while the displayed Y proxy is normalized.
                Assert.Same(sources, Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!));
                var image = view.EditorContext.ProcessingContext;
                var full = Assert.IsType<AlgorithmInput>(await ImageAlgorithmInputFactory.TryAcquireLuminanceAsync(image, null, default));
                using (full.Image)
                {
                    var strip = Assert.IsType<AlgorithmInput>(await ImageAlgorithmInputFactory.TryAcquireLuminanceRegionAsync(image, new(1, 0, 1, 2), default));
                    using (strip.Image)
                    {
                        Assert.Equal(AlgorithmInput.CieLuminance, strip.ColorSpace);
                        Assert.Equal(full.SourceRevision, strip.SourceRevision);
                        Assert.Equal((1, 2, AlgorithmImageFormat.Gray32Float), (strip.Image.Width, strip.Image.Height, strip.Image.Format));
                        var values = MemoryMarshal.Cast<byte, float>(full.Image.Data.Span).ToArray();
                        Assert.Equal(new[] { values[1], values[3] }, MemoryMarshal.Cast<byte, float>(strip.Image.Data.Span).ToArray());
                        Assert.Equal((float)profile.Read(1, 0, channels == 1 ? 1 : 4), values[1]);
                    }
                }
                var profileParameters = new ImageProfileParameters { SampleSpacingPixels = 0.5 };
                var invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageProfile, profileParameters, new PolylineAlgorithmRoi([new(0, 0), new(1, 0)]));
                using var result = new ImageProfileAlgorithmProvider().ExecuteMeasurement(invocation, profileParameters, profile,
                    new ImageSelectionScope(Guid.NewGuid(), 1, profile.Width, profile.Height, 96, 96), default);
                Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
                var row = result.GetArtifact<AlgorithmTableArtifact>()!.Rows[1];
                double expectedY = (Sample(0, channels == 1 ? 0 : 1) + Sample(1, channels == 1 ? 0 : 1)) / 2 * (channels == 1 ? 2 : 3);
                Assert.Equal(expectedY, row["CIE Y"].GetDouble());
                if (channels == 3)
                {
                    double x = row["CIE X"].GetDouble(), y = row["CIE Y"].GetDouble(), z = row["CIE Z"].GetDouble();
                    Assert.Equal(x / (x + y + z), row["CIE x"].GetDouble());
                    Assert.Equal(y / (x + y + z), row["CIE y"].GetDouble());
                }
                await SelectFileLayer(view, layers.Single(l => l.Id == "composite"));
                Assert.Equal(expectedHash, ColorVisionPixelBinding.ComputeSha256((BitmapSource)view.Presentation.DisplaySource!));
                if (channels == 3)
                    foreach (string name in new[] { "red", "green", "blue" })
                    {
                        await SelectFileLayer(view, layers.Single(l => l.Id == "cie-y"));
                        await SelectFileLayer(view, layers.Single(l => l.Id == name));
                        var input = await ImageAlgorithmInputFactory.AcquireForRingGhostAsync(view.EditorContext.ProcessingContext, null, default);
                        using (input.Image)
                        {
                            Assert.Equal(AlgorithmInput.CieLuminance, input.ColorSpace);
                            Assert.Equal(Enumerable.Range(0, 4).Select(pixel => (float)(Sample(pixel, 1) * 3)),
                                MemoryMarshal.Cast<byte, float>(input.Image.Data.Span).ToArray());
                        }
                        BitmapSource display = Assert.IsAssignableFrom<BitmapSource>(view.Presentation.DisplaySource);
                        int stride = 2 * (bits / 8);
                        byte[] samples = new byte[stride * 2];
                        display.CopyPixels(samples, stride, 0);
                        int channel = name == "red" ? 0 : name == "green" ? 1 : 2;
                        for (int pixel = 0; pixel < 4; pixel++)
                            Assert.Equal(Sample(pixel, channel), bits == 8 ? samples[pixel] : BitConverter.ToUInt16(samples, pixel * 2));
                        Assert.Equal(expectedHash, ColorVisionPixelBinding.ComputeSha256((BitmapSource)view.ViewBitmapSource));
                        view.ComboBoxLayers.SelectedItem = layers.Single(l => l.Id == "composite");
                        Assert.Equal(expectedHash, ColorVisionPixelBinding.ComputeSha256((BitmapSource)view.Presentation.DisplaySource!));
                    }
                Assert.Same(sources, Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!));
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RingGhostChecksOriginalRedClippingWhenCalibratedYIsFinite(bool clipped)
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            const int size = 384;
            var rgb = new ushort[size * size * 3];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    double radius = Math.Sqrt(Math.Pow(x - 192, 2) + Math.Pow(y - 192, 2));
                    bool primary = Math.Abs(radius - 128) <= 5;
                    int index = (y * size + x) * 3;
                    rgb[index] = (ushort)(primary && clipped ? ushort.MaxValue : 400);
                    rgb[index + 1] = (ushort)(primary ? 10000 : Math.Abs(radius - 82) <= 4 ? 80 : Math.Abs(radius - 48) <= 3 ? 30 : 1);
                }
            var pixels = BitmapSource.Create(size, size, 96, 96, PixelFormats.Rgb48, null, rgb, size * 6);
            pixels.Freeze();
            var matrix = new ColorCalibrationSnapshot { Width = size, Height = size, RawBpp = 16, Channels = 3,
                TransformKind = 0, Coefficients = [1, 0, 0, 0, 1, 0, 0, 0, 1], Exposure = [1, 1, 1] };
            await WpfTestHost.Invoke(() => Publish(view, new(pixels, Parameters(pixels, matrix, 3), "calibrated.tiff")));
            var input = await WpfTestHost.Invoke(() => ImageAlgorithmInputFactory.AcquireForRingGhostAsync(view.EditorContext.ProcessingContext, null, default).AsTask());
            var provider = WpfTestHost.Invoke(() => Assert.IsAssignableFrom<IImageLuminanceSource>(view.ImageContentCapability));
            using (input.Image)
            {
                Assert.Equal(AlgorithmInput.CieLuminance, input.ColorSpace);
                var result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
                {
                    Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.RingGhost, new RingGhostMeasurementParameters()),
                    Inputs = [input], RequiredCapabilities = AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Headless,
                });
                using var verified = await provider.CheckRingGhostSaturationAsync(result, default);
                Assert.Equal(AlgorithmResultStatus.Succeeded, verified.Status);
                var measurement = verified.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
                Assert.Equal(clipped, measurement.GetProperty("primarySaturationWarning").ValueKind == System.Text.Json.JsonValueKind.String);
            }
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultiBlockRgb48PublishesMeasurementsOnlyForTheBoundPixels(bool bound)
    {
        const int width = 1025, height = 173;
        const int stride = width * 6 + 8;
        ushort[] samples = new ushort[stride / sizeof(ushort) * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = y * (stride / sizeof(ushort)) + x * 3;
                samples[offset] = (ushort)(10 + x);
                samples[offset + 1] = (ushort)(200 + y);
                samples[offset + 2] = (ushort)(2000 + x + y);
            }
        }
        BitmapSource pixels = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb48, null, samples, stride);
        pixels.Freeze();
        ColorCalibrationSnapshot snapshot = new()
        {
            Width = width, Height = height, RawBpp = 16, Channels = 3, TransformKind = 0,
            Coefficients = [1, 0, 0, 0, 1, 0, 0, 0, 1], Exposure = [1, 1, 1]
        };
        ColorVisionTiffParameters parameters = Parameters(pixels, snapshot, 3);
        parameters.PixelSha256 = bound ? parameters.PixelSha256!.ToLowerInvariant() : new string('0', 64);

        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            await WpfTestHost.Invoke(() => Publish(view, new(pixels, parameters, "rgb48.tif")));
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(bound, view.Config.GetProperties<bool>("HasCieMeasurements"));
                Assert.NotNull(view.Config.GetProperties<ColorCalibrationSnapshot>(RawCalibrationInformationProvider.MetadataKey));
                Assert.NotNull(view.ViewBitmapSource);
                if (bound)
                {
                    var option = Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!);
                    using IImageProfileMeasurementSource profile = option.Open(default);
                    foreach ((int x, int y) in new[] { (0, 0), (40, 86), (width - 1, height - 1) })
                    {
                        Assert.Equal(2000 + x + y, profile.Read(x, y, 0));
                        Assert.Equal(200 + y, profile.Read(x, y, 1));
                        Assert.Equal(10 + x, profile.Read(x, y, 2));
                    }
                }
                else
                {
                    Assert.Null(view.EditorContext.ProcessingContext.ProfileMeasurementSources);
                    Assert.Empty(view.ImageContentCapability!.GetEditorTools());
                }
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Fact]
    public async Task OwnedRgb48TiffDefersRawSamplesAndRejectsRetiredProbeResults()
    {
        const int width = 4099, height = 2741;
        const int distance = 100;
        const int centerX = width - 3, centerY = 3;
        string path = Path.Combine(Path.GetTempPath(), $"cv-owned-rgb48-{Guid.NewGuid():N}.tiff");
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            var snapshot = new ColorCalibrationSnapshot
            {
                Width = width, Height = height, RawBpp = 16, Channels = 3, TransformKind = 0,
                Coefficients = [1, 0, 0, 0, 1, 0, 0, 0, 1], Exposure = [1, 1, 1],
            };
            BitmapSource pixels = CreateBoundPixels();
            CalibratedImageExport.Save(pixels, Parameters(pixels, snapshot, 3), path);
            await WpfTestHost.Invoke(() => { view.OpenImage(path); return view.ImageOpenCompletion; });

            // An OnLoad TIFF stays measurable while another handle excludes all file readers.
            using FileStream writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
            await WpfTestHost.Invoke(async () =>
            {
                var capability = Assert.IsAssignableFrom<CalibratedImageCapability>(view.ImageContentCapability);
                PoiMeasurementBuffer buffer = await capability.PrepareMeasurementAsync();
                RawColorMeasurementSource raw = Assert.IsType<RawColorMeasurementSource>(buffer.RawSource);
                Assert.True(raw.HasDeferredBitmap);
                PoiMeasurementPoint probe = new(centerX, centerY, distance * 2, distance * 2, PoiMeasurementShape.Circle);
                var sparse = Assert.IsType<CvcieProbeResult>(await capability.CalculateProbeAsync(probe, default));
                Assert.Equal(ExpectedCircleAverage(), (sparse.Measurement.X, sparse.Measurement.Y, sparse.Measurement.Z));
                Assert.True(raw.HasDeferredBitmap);

                var profileOption = Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!);
                using var profile = Assert.IsAssignableFrom<IBatchedImageProfileMeasurementSource>(profileOption.Open(default));
                Assert.True(raw.HasDeferredBitmap);
                double red = 100 + (centerX & 31), green = 200 + (centerY & 31), blue = 300 + ((centerX + centerY) & 31);
                double[] samples = new double[12];
                profile.ReadPixels(new[] { (centerX, centerY), (0, 0) }, samples);
                Assert.Equal(new[] { blue, green, red, red, green, blue, 300d, 200d, 100d, 100d, 200d, 300d }, samples);
                for (int channel = 0; channel < profile.RawChannelCount; channel++)
                    Assert.Equal(samples[channel], profile.Read(centerX, centerY, channel));
                var strip = Assert.IsType<AlgorithmInput>(await ImageAlgorithmInputFactory.TryAcquireLuminanceRegionAsync(
                    view.EditorContext.ProcessingContext, new(100, 30, 525, 3), default));
                using (strip.Image)
                {
                    Assert.Equal(Enumerable.Range(0, 525 * 3).Select(i => (float)(200 + ((30 + i / 525) & 31))),
                        MemoryMarshal.Cast<byte, float>(strip.Image.Data.Span).ToArray());
                }
                Assert.True(raw.HasDeferredBitmap);

                string[] previewIds = ["cie-x", "cie-y", "cie-z"];
                (int X, int Y)[] previewPoints = [(0, 0), (centerX, centerY), (49, 29), (width - 1, height - 1)];
                var layers = Assert.IsAssignableFrom<IReadOnlyList<ImageLayerDescriptor>>(view.ComboBoxLayers.ItemsSource);
                WriteableBitmap initialEditable = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                long initialRevision = view.ImageRevision;
                long initialContentVersion = view.ContentVersion;
                foreach (string channel in new[] { "red", "blue" })
                {
                    await SelectFileLayer(view, layers.Single(layer => layer.Id == channel));
                    foreach (var (x, y) in previewPoints)
                    {
                        ushort expected = (ushort)(channel == "red" ? 100 + (x & 31) : 300 + ((x + y) & 31));
                        AssertChannelPixel(x, y, expected);
                    }
                }
                Assert.Same(initialEditable, view.ViewBitmapSource);
                Assert.False(initialEditable.IsFrozen);
                Assert.Equal(initialRevision, view.ImageRevision);
                Assert.Equal(initialContentVersion, view.ContentVersion);
                Assert.True(raw.HasDeferredBitmap);

                byte[] gray = new byte[1];
                for (int channel = 0; channel < previewIds.Length; channel++)
                {
                    await SelectFileLayer(view, layers.Single(layer => layer.Id == previewIds[channel]));
                    BitmapSource preview = Assert.IsAssignableFrom<BitmapSource>(view.Presentation.DisplaySource);
                    Assert.Equal(PixelFormats.Gray8, preview.Format);
                    Assert.Equal(width, preview.PixelWidth);
                    Assert.Equal(height, preview.PixelHeight);
                    foreach (var (x, y) in previewPoints)
                    {
                        int pattern = channel switch { 0 => x, 1 => y, _ => x + y };
                        byte expectedGray = (byte)Math.Round((pattern & 31) / 31d * byte.MaxValue);
                        preview.CopyPixels(new Int32Rect(x, y, 1, 1), gray, 1, 0);
                        Assert.Equal(expectedGray, gray[0]);
                    }
                }
                Assert.Equal(Rgb48MeasurementLayerRenderer.IsSupported, raw.HasDeferredBitmap);
                Assert.Same(profileOption, Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!));

                long contentVersion = view.ContentVersion;
                bool rawDeferred = raw.HasDeferredBitmap;
                await SelectFileLayer(view, layers.Single(layer => layer.Id == "red"));
                AssertChannelPixel(centerX, centerY, (ushort)(100 + (centerX & 31)));
                AssertRestoredColor();

                await SelectFileLayer(view, layers.Single(layer => layer.Id == "cie-y"));
                await SelectFileLayer(view, layers.Single(layer => layer.Id == "composite"));
                AssertRestoredColor();
                Assert.Same(view.ViewBitmapSource, view.Presentation.DisplaySource);
                Assert.Equal(contentVersion, view.ContentVersion);
                Assert.Equal(rawDeferred, raw.HasDeferredBitmap);
                Assert.Same(capability, view.ImageContentCapability);
                Assert.Same(buffer, await capability.PrepareMeasurementAsync());
                Assert.Same(profileOption, Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!));

                void AssertChannelPixel(int x, int y, ushort expected)
                {
                    BitmapSource preview = Assert.IsAssignableFrom<BitmapSource>(view.Presentation.DisplaySource);
                    Assert.Equal(PixelFormats.Gray16, preview.Format);
                    ushort[] pixel = new ushort[1];
                    preview.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, sizeof(ushort), 0);
                    Assert.Equal(expected, pixel[0]);
                }

                void AssertRestoredColor()
                {
                    WriteableBitmap editable = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                    Assert.False(editable.IsFrozen);
                    Assert.Equal(PixelFormats.Rgb48, editable.Format);
                    ushort[] rgb = new ushort[3];
                    editable.CopyPixels(new Int32Rect(centerX, centerY, 1, 1), rgb, 3 * sizeof(ushort), 0);
                    Assert.Equal(new[]
                    {
                        (ushort)(100 + (centerX & 31)), (ushort)(200 + (centerY & 31)), (ushort)(300 + ((centerX + centerY) & 31)),
                    }, rgb);
                }

                using var borrowed = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                Task borrower = Task.Run(() => raw.BorrowRaw(file =>
                {
                    borrowed.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(15)));
                    return file.Data.Length;
                }));
                Action? finishRetirement = null;
                Task<CvcieProbeResult?>? pending = null;
                Task<CvcieProbeResult?>? cancelled = null;
                using var cancellation = new CancellationTokenSource();
                try
                {
                    Assert.True(await Task.Run(() => borrowed.Wait(TimeSpan.FromSeconds(15))));
                    Assert.False(raw.HasDeferredBitmap);
                    // Both probe requests wait behind the same full-RAW borrower outside the dispatcher.
                    cancelled = capability.CalculateProbeAsync(probe, cancellation.Token).AsTask();
                    pending = capability.CalculateProbeAsync(probe, default).AsTask();
                    cancellation.Cancel();
                    finishRetirement = capability.DetachForRetirement(view.ContentVersion);
                }
                finally
                {
                    release.Set();
                    try { await borrower; }
                    finally { finishRetirement?.Invoke(); }
                }

                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled!);
                Assert.Null(await pending!);
                Assert.Throws<ObjectDisposedException>(() => raw.Calculate([probe], false));
                Assert.Throws<ObjectDisposedException>(() => profile.Read(centerX, centerY, 0));

                // A public publisher can pair the old decoded record with different display pixels.
                DecodedImageContent retained = Assert.IsType<DecodedImageContent>(view.ImageContent);
                var location = new Int32Rect(centerX, centerY, 1, 1);
                initialEditable.WritePixels(location, new ushort[] { 42151, 59212, 61479 }, 3 * sizeof(ushort), 0);
                await view.PublishDecodedImageContentAsync(retained, initialEditable);
                await SelectFileLayer(view, view.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>().Single(layer => layer.Id == "green"));
                AssertChannelPixel(centerX, centerY, 59212);

                initialEditable.WritePixels(location, new ushort[] { 42151, 59212, 64003 }, 3 * sizeof(ushort), 0);
                view.NotifySourcePixelsChanged();
                Assert.Null(view.ImageContentCapability);
                await ObserveChannelPresentation(view, () => view.ExtractChannel(2));
                AssertChannelPixel(centerX, centerY, 64003);
                view.Clear();
            });
        }
        finally
        {
            WpfTestHost.Invoke(view.Dispose);
            File.Delete(path);
        }

        static BitmapSource CreateBoundPixels()
        {
            ushort[] samples = GC.AllocateUninitializedArray<ushort>(width * height * 3);
            int offset = 0;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    samples[offset++] = (ushort)(100 + (x & 31));
                    samples[offset++] = (ushort)(200 + (y & 31));
                    samples[offset++] = (ushort)(300 + ((x + y) & 31));
                }

            BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb48, null, samples, width * 6);
            bitmap.Freeze();
            return bitmap;
        }

        static (float X, float Y, float Z) ExpectedCircleAverage()
        {
            int red = 0, green = 0, blue = 0, count = 0;
            for (int y = 0; y <= centerY + distance; y++)
                for (int x = centerX - distance; x < width; x++)
                    if ((x - centerX) * (x - centerX) + (y - centerY) * (y - centerY) < distance * distance)
                    {
                        red += 100 + (x & 31);
                        green += 200 + (y & 31);
                        blue += 300 + ((x + y) & 31);
                        count++;
                    }
            return ((float)((double)red / count), (float)((double)green / count), (float)((double)blue / count));
        }
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("switch")]
    [InlineData("clear")]
    [InlineData("close")]
    public async Task EmbeddedProfilesRetireWithTheirContentIncludingCachedSamples(string mutation)
    {
        ImageView view = await OpenMonochromeFixture();
        try
        {
            ImageProfileSourceOption option = WpfTestHost.Invoke(() => Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!));
            using IImageProfileMeasurementSource profile = option.Open(default);
            Assert.Equal(20, profile.Read(0, 0, 1)); // Populate the per-pixel XYZ cache.
            using CancellationTokenSource cancellation = new();
            using (IImageProfileMeasurementSource canceled = option.Open(cancellation.Token))
            {
                cancellation.Cancel();
                Assert.Throws<OperationCanceledException>(() => canceled.Read(0, 0, 1));
            }
            using (IImageProfileMeasurementSource disposed = option.Open(default))
            {
                disposed.Dispose();
                Assert.Throws<ObjectDisposedException>(() => disposed.Read(0, 0, 1));
            }
            Assert.Equal(20, profile.Read(0, 0, 1)); // Disposing a reader must not dispose its owner.
            await WpfTestHost.Invoke(async () =>
            {
                switch (mutation)
                {
                    case "edit": view.CommitSourcePixels(new WriteableBitmap((BitmapSource)view.ViewBitmapSource)); break;
                    case "clear": view.Clear(); break;
                    case "close": view.Dispose(); break;
                    case "switch":
                        BitmapSource pixels = CreatePixels(8, 1);
                        var snapshot = new ColorCalibrationSnapshot
                        {
                            Width = 2, Height = 2, RawBpp = 8, Channels = 1, TransformKind = 2,
                            Coefficients = [3, 0, 0, 0, 0, 0, 0, 0, 0], Exposure = [1, 1, 1]
                        };
                        await Publish(view, new(pixels, Parameters(pixels, snapshot, 1), "replacement.png"));
                        using (var replacement = Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!).Open(default))
                            Assert.Equal(30, replacement.Read(0, 0, 1));
                        break;
                }
                if (mutation != "switch") Assert.Null(view.EditorContext.ProcessingContext.ProfileMeasurementSources);
            });
            Assert.Throws<ObjectDisposedException>(() => profile.Read(0, 0, 0));
            Assert.Throws<ObjectDisposedException>(() => profile.Read(0, 0, 1));
            var batch = Assert.IsAssignableFrom<IBatchedImageProfileMeasurementSource>(profile);
            (int, int)[] pixels = [(0, 0)];
            Assert.Throws<ObjectDisposedException>(() => batch.ReadPixels(pixels, new double[profile.RawChannelCount]));
            Assert.Throws<ObjectDisposedException>(() => option.Open(default));
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Theory]
    [InlineData(16, 1)]
    [InlineData(8, 3)]
    public async Task LosslessSamplesShareRawMeasurementAndEditingRevokesCapability(int bits, int channels)
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            BitmapSource pixels = CreatePixels(bits, channels);
            ColorCalibrationSnapshot snapshot = new()
            {
                Width = 2, Height = 2, RawBpp = bits, Channels = channels,
                TransformKind = channels == 1 ? 2 : 0, Coefficients = [2, 0, 0, 0, 3, 0, 0, 0, 4],
                Exposure = [10, 20, 30], InterleavedBgr = bits == 8
            };
            ColorVisionTiffParameters parameters = Parameters(pixels, snapshot, channels);
            DecodedImageContent content = new(pixels, parameters, "fixture.png");
            await WpfTestHost.Invoke(() => Publish(view, content));
            await WpfTestHost.Invoke(async () =>
            {
                CalibratedImageCapability capability = Assert.IsAssignableFrom<CalibratedImageCapability>(view.ImageContentCapability);
                PoiMeasurementBuffer buffer = await capability.PrepareMeasurementAsync();
                var points = new PoiMeasurementPoint[] { new(0, 0, 1, 1, PoiMeasurementShape.Point), new(0, 0, 2, 2, PoiMeasurementShape.Rect) };
                PoiMeasurementResult[] results = PoiMeasurementService.CalculateRaw(buffer, points);
                Assert.Equal(channels, buffer.Channels);
                Assert.Equal(channels == 1 ? 20 : 36, results[0].Y);
                if (channels == 3) { Assert.Equal(20, results[0].X); Assert.Equal(56, results[0].Z); }
                Assert.Equal(channels == 1 ? 50 : 81, results[1].Y);
                Assert.True(view.Config.GetProperties<bool>("HasCieMeasurements"));
                view.SetDisplayLayerSource(new WriteableBitmap(pixels));
                Assert.Same(capability, view.ImageContentCapability);
                CvcieProbeResult probe = Assert.IsType<CvcieProbeResult>(await capability.CalculateProbeAsync(points[0], default));
                Assert.Equal(results[0], probe.Measurement);
                view.SetImageSource(new WriteableBitmap(pixels), false, true);
                Assert.Null(view.ImageContentCapability);
                Assert.False(view.Config.GetProperties<bool>("HasCieMeasurements"));
                Assert.NotNull(view.Config.GetProperties<ColorCalibrationSnapshot>(RawCalibrationInformationProvider.MetadataKey));
                Assert.Throws<InvalidOperationException>(() => capability.PrepareMeasurementAsync());
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Fact]
    public async Task Rgb48BindingPreservesChannelsAcrossBlocksAndTheFinalPixels()
    {
        const int width = 641, height = 149;
        ushort[] rgb = new ushort[width * height * 3];
        new Random(9331).NextBytes(MemoryMarshal.AsBytes(rgb.AsSpan()));
        var snapshot = new ColorCalibrationSnapshot
        {
            Width = width, Height = height, RawBpp = 16, Channels = 3, TransformKind = 0,
            Coefficients = [2, 0, 0, 0, 3, 0, 0, 0, 4], Exposure = [1, 1, 1],
        };
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            await WpfTestHost.Invoke(() =>
            {
                BitmapSource original = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb48, null, rgb, width * 6);
                original.Freeze();
                return Publish(view, new(original, Parameters(original, snapshot, 3), "rgb48-blocks.tiff"));
            });

            ImageProfileSourceOption option = WpfTestHost.Invoke(() => Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!));
            using IImageProfileMeasurementSource profile = option.Open(default);
            var batched = Assert.IsAssignableFrom<IBatchedImageProfileMeasurementSource>(profile);
            (int X, int Y)[] points = [.. Enumerable.Range(0, 24).Select(x => (x, 0)), (640, 135), (0, 136), (640, 148)];
            double[] actual = new double[points.Length * profile.RawChannelCount];
            batched.ReadPixels(points, actual);
            for (int index = 0; index < points.Length; index++)
            {
                int start = (points[index].Y * width + points[index].X) * 3;
                ushort red = rgb[start], green = rgb[start + 1], blue = rgb[start + 2];
                Assert.Equal(new double[] { blue, green, red, 2 * red, 3 * green, 4 * blue }, actual.AsSpan(index * 6, 6).ToArray());
            }
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Theory]
    [InlineData("mismatched-pixels")]
    [InlineData("mismatched-depth")]
    [InlineData("unknown-schema")]
    [InlineData("display")]
    [InlineData("record-only")]
    public async Task UnboundParametersRemainReadableWithoutMeasurementTools(string reason)
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            BitmapSource pixels = CreatePixels(8, 3);
            ColorCalibrationSnapshot snapshot = new()
            {
                Width = 2, Height = 2, RawBpp = 8, Channels = 3, TransformKind = 0,
                Coefficients = [1, 0, 0, 0, 1, 0, 0, 0, 1], Exposure = [1, 1, 1], CanReplay = reason != "record-only"
            };
            ColorVisionTiffParameters parameters = Parameters(pixels, snapshot, 3);
            if (reason == "mismatched-pixels") parameters.PixelSha256 = new string('0', 64);
            if (reason == "mismatched-depth") parameters.Bpp = 16;
            if (reason == "unknown-schema") parameters.Schema = "ColorVision.CVImage/999";
            if (reason == "display") parameters.PixelRole = "display";
            await WpfTestHost.Invoke(() => Publish(view, new(pixels, parameters, "fixture.tif")));
            await WpfTestHost.Invoke(async () =>
            {
                Assert.False(view.Config.GetProperties<bool>("HasCieMeasurements"));
                Assert.Empty(view.ImageContentCapability!.GetEditorTools());
                Assert.Equal("TIF", view.SelectedLayer?.DisplayName);
                Assert.NotNull(view.Config.GetProperties<ColorCalibrationSnapshot>(RawCalibrationInformationProvider.MetadataKey));
                Assert.NotNull(view.ViewBitmapSource);
                Assert.Null(view.EditorContext.ProcessingContext.ProfileMeasurementSources);
                var image = view.EditorContext.ProcessingContext;
                Assert.Null(await ImageAlgorithmInputFactory.TryAcquireLuminanceAsync(image, null, default));
                Assert.Null(await ImageAlgorithmInputFactory.TryAcquireLuminanceRegionAsync(image, new(0, 0, 1, 2), default));
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Fact]
    public async Task FloatYReopensActualNegativeSamplesWithoutApplyingRecordedMatrixAgain()
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            BitmapSource pixels = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray32Float, null, new float[] { -2, 0, 4, 6 }, 8);
            pixels.Freeze();
            ColorVisionTiffParameters parameters = new()
            {
                Rows = 2, Cols = 2, Bpp = 32, PixelChannels = 1, PixelRole = "xyz-channel", MeasurementChannel = "Y",
                PixelLayout = pixels.Format.ToString(), PixelSha256 = ColorVisionPixelBinding.ComputeSha256(pixels)
            };
            await WpfTestHost.Invoke(() => Publish(view, new(pixels, parameters, "y.tif")));
            await WpfTestHost.Invoke(async () =>
            {
                Assert.Equal("TIF+", view.SelectedLayer?.DisplayName);
                Assert.Contains("CIE Y", Assert.IsType<string>(view.ComboBoxLayers.ToolTip));
                var layers = view.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>().ToArray();
                await SelectFileLayer(view, Assert.Single(layers, layer => layer.Id == "cie-y"));
                Assert.Equal(PixelFormats.Gray8, Assert.IsType<WriteableBitmap>(view.ViewBitmapSource).Format);
                var input = await ImageAlgorithmInputFactory.AcquireForRingGhostAsync(view.EditorContext.ProcessingContext, null, default);
                using (input.Image)
                {
                    Assert.Equal(AlgorithmInput.CieLuminance, input.ColorSpace);
                    Assert.Equal(new float[] { -2, 0, 4, 6 }, MemoryMarshal.Cast<byte, float>(input.Image.Data.Span).ToArray());
                }
                await SelectFileLayer(view, Assert.Single(layers, layer => layer.Id == "composite"));
                WriteableBitmap restored = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                Assert.False(restored.IsFrozen);
                Assert.Equal(PixelFormats.Gray32Float, restored.Format);
                Assert.Equal(parameters.PixelSha256, ColorVisionPixelBinding.ComputeSha256(restored));

                CalibratedImageCapability capability = Assert.IsAssignableFrom<CalibratedImageCapability>(view.ImageContentCapability);
                await AssertSignedPoiResults(view, capability);
                var option = Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!);
                using IImageProfileMeasurementSource profile = option.Open(default);
                Assert.Equal(new[] { "CIE Y" }, profile.ChannelNames);
                Assert.Equal(-2, profile.Read(0, 0, 0));
                Assert.Equal(6, profile.Read(1, 1, 0));
                var batch = Assert.IsAssignableFrom<IBatchedImageProfileMeasurementSource>(profile);
                (int X, int Y)[] points = [(1, 1), (0, 0)];
                double[] values = new double[points.Length];
                batch.ReadPixels(points, values);
                Assert.Equal(new double[] { 6, -2 }, values);
                view.Clear();
                Assert.Null(view.ImageContentCapability);
                Assert.Throws<ObjectDisposedException>(() => profile.Read(0, 0, 0));
                Assert.Throws<ObjectDisposedException>(() => batch.ReadPixels(points, values));
                Assert.Throws<ObjectDisposedException>(() => option.Open(default));
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void EmbeddedCieBatchesPreservePointOrderAndRawValuesAcrossBorrowBoundaries(int channels)
    {
        float[] values = [-2, 0, 4, 6, float.PositiveInfinity, 0.123456789f, 3, 9, float.NaN, -7, 31, 0.125f];
        byte[] bytes = MemoryMarshal.AsBytes(values.AsSpan(0, 4 * channels)).ToArray();
        using var owner = new PoiMeasurementBuffer(bytes, 2, 2, 32, channels);
        using var cancellation = new CancellationTokenSource();
        var option = Assert.Single(EmbeddedImageProfileSource.CreateOptions(owner, null, new EmbeddedProfileLifetime()));
        using var profile = Assert.IsAssignableFrom<IBatchedImageProfileMeasurementSource>(option.Open(cancellation.Token));
        var points = Enumerable.Range(0, 1027).Select(i => (X: 1 - i % 2, Y: i / 2 % 2)).ToArray();
        double[] actual = new double[points.Length * channels];

        profile.ReadPixels(points, actual);

        double[] expected = points.SelectMany(point => Enumerable.Range(0, channels)
            .Select(channel => profile.Read(point.X, point.Y, channel))).ToArray();
        Assert.Equal(expected.Select(BitConverter.DoubleToInt64Bits), actual.Select(BitConverter.DoubleToInt64Bits));
        Assert.Throws<ArgumentException>(() => profile.ReadPixels(points, actual.AsMemory(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => profile.ReadPixels(new (int, int)[] { (2, 1) }, actual));
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => profile.ReadPixels(points, actual));
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public async Task LiveXyzLayerSelectionReadsOnlyItsOwnPlane(int bpp)
    {
        double[] values = [-10, 0, 10, 20, 10, 0, 4, 4, 4];
        byte[] data = bpp == 32
            ? values.SelectMany(value => BitConverter.GetBytes((float)value)).ToArray()
            : values.SelectMany(BitConverter.GetBytes).ToArray();
        byte[] original = (byte[])data.Clone();
        using CVCIEFile xyz = new() { Cols = 3, Rows = 1, Channels = 3, Bpp = bpp, Data = data, FileExtType = CVType.CIE };
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            await WpfTestHost.Invoke(async () =>
            {
                WriteableBitmap composite = new(3, 1, 96, 96, PixelFormats.Gray8, null);
                view.SetImageSource(composite);
                view.SetLayerController(CvRawLayerController.CreateLive(view, xyz, composite, "composite"));
                var layers = view.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>().ToArray();
                (string Id, byte[] Expected)[] channels =
                [
                    ("cie-x", [0, 128, 255]),
                    ("cie-y", [255, 128, 0]),
                    ("cie-z", [0, 0, 0]),
                ];
                foreach (var (id, expected) in channels)
                {
                    await SelectFileLayer(view, Assert.Single(layers, layer => layer.Id == id));
                    Assert.Equal(id, view.SelectedLayer?.Id);
                    WriteableBitmap display = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                    Assert.Equal(PixelFormats.Gray8, display.Format);
                    byte[] pixels = new byte[3];
                    display.CopyPixels(pixels, 3, 0);
                    Assert.Equal(expected, pixels);
                }
            });
            Assert.Equal(original, data);
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PixelEditReenteredFromLayerNotificationRevokesMeasurement(bool commitPixels)
    {
        ImageView view = await OpenMonochromeFixture();
        try
        {
            WpfTestHost.Invoke(() =>
            {
                var capability = Assert.IsAssignableFrom<CalibratedImageCapability>(view.ImageContentCapability);
                bool edited = false;
                view.EditorContext.ProcessingContext.ProfileMeasurementSources = [];
                view.ImageSourceLoaded += (_, _) =>
                {
                    if (edited) return;
                    edited = true;
                    var replacement = new WriteableBitmap(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray16, null,
                        new ushort[] { 99, 99, 99, 99 }, 4));
                    if (commitPixels) view.CommitSourcePixels(replacement);
                    else view.SetImageSource(replacement);
                };
                view.SetDisplayLayerSource(new WriteableBitmap((BitmapSource)view.ViewBitmapSource));
                Assert.True(edited);
                Assert.Null(view.ImageContentCapability);
                Assert.Null(view.ImageContent);
                Assert.False(view.Config.GetProperties<bool>("HasCieMeasurements"));
                Assert.Null(view.EditorContext.ProcessingContext.ProfileMeasurementSources);
                Assert.NotNull(view.Config.GetProperties<ColorCalibrationSnapshot>(RawCalibrationInformationProvider.MetadataKey));
                Assert.Throws<InvalidOperationException>(() => capability.PrepareMeasurementAsync());
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Fact]
    public async Task OldRetirementCannotEraseNewCapabilityOrAdvanceItsRevision()
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        BlockingCapability old = new(block: true), replacement = new(block: false);
        Task? retirement = null;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                view.SetImageSource(new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray16, null));
                view.AttachImageContentCapability(old);
            });
            retirement = Task.Run(view.NotifySourcePixelsChanged);
            await old.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WpfTestHost.Invoke(() => view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task);
            WpfTestHost.Invoke(() => Assert.Null(view.ComboBoxLayers.ItemsSource));
            long revision = WpfTestHost.Invoke(() =>
            {
                view.SetImageSource(new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray16, null));
                view.AttachImageContentCapability(replacement);
                return view.ImageRevision;
            });
            old.Continue.TrySetResult();
            await retirement.WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(() =>
            {
                Assert.Same(replacement, view.ImageContentCapability);
                Assert.Equal(revision, view.ImageRevision);
                Assert.NotNull(view.ComboBoxLayers.ItemsSource);
                Assert.Equal(1, old.DisposeCount);
                Assert.Equal(0, replacement.DisposeCount);
            });
        }
        finally
        {
            old.Continue.TrySetResult();
            if (retirement != null) await retirement.WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(view.Dispose);
        }
        Assert.Equal(1, replacement.DisposeCount);
    }

    [Fact]
    public async Task DetachedCleanupCannotRetireReactivatedCvRawOpener()
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            var state = WpfTestHost.Invoke(() =>
            {
                view.SetImageSource(new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray16, null));
                var opener = new CVRawOpen(view.EditorContext);
                opener.AttachLiveCvcie(view, 2, 2, 32, 1, new byte[16], [1]);
                Action release = opener.DetachForRetirement(view.ContentVersion);
                opener.AttachLiveCvcie(view, 2, 2, 32, 1,
                    new float[] { 7, 8, 9, 10 }.SelectMany(BitConverter.GetBytes).ToArray(), [1]);
                IEditorToggleTool probe = opener.GetEditorTools().OfType<IEditorToggleTool>().First();
                probe.IsChecked = true;
                return (Opener: opener, Release: release, Probe: probe);
            });
            await Task.Run(state.Release);
            // Drain the queued UI retirement; no timing or scheduler-count assumption is involved.
            await WpfTestHost.Invoke(() => view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task);
            await WpfTestHost.Invoke(async () =>
            {
                Assert.Same(state.Opener, view.ImageContentCapability);
                Assert.True(view.Config.GetProperties<bool>("IsCVCIE"));
                Assert.True(state.Probe.IsChecked);
                CvcieProbeResult probe = Assert.IsType<CvcieProbeResult>(await state.Opener.CalculateProbeAsync(
                    new(0, 0, 1, 1, PoiMeasurementShape.Point), default));
                Assert.Equal(7, probe.Measurement.Y);
                var strip = Assert.IsType<AlgorithmInput>(await ImageAlgorithmInputFactory.TryAcquireLuminanceRegionAsync(
                    view.EditorContext.ProcessingContext, new(0, 1, 2, 1), default));
                using (strip.Image)
                    Assert.Equal(new float[] { 9, 10 }, MemoryMarshal.Cast<byte, float>(strip.Image.Data.Span).ToArray());
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); }
    }

    [Fact]
    public async Task OpenerBufferReuseWaitsForDetachedMeasurementReaders()
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? reader = null;
        Task? retirement = null;
        try
        {
            var state = WpfTestHost.Invoke(() =>
            {
                view.SetImageSource(new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray16, null));
                using ColorVision.FileIO.CVCIEFile raw = new()
                {
                    Cols = 2, Rows = 2, Channels = 1, Bpp = 16, Data = new byte[8]
                };
                ColorCalibrationSnapshot snapshot = new()
                {
                    Width = 2, Height = 2, RawBpp = 16, Channels = 1, TransformKind = 2,
                    Coefficients = [2, 0, 0, 0, 0, 0, 0, 0, 0], Exposure = [1, 1, 1]
                };
                var buffer = new PoiMeasurementBuffer(raw, snapshot);
                var opener = new CVRawOpen(view.EditorContext);
                opener.InitializeEmbedded(buffer, snapshot, "fixture.cvraw", null);
                view.AttachImageContentCapability(opener);
                var option = Assert.Single(view.EditorContext.ProcessingContext.ProfileMeasurementSources!);
                var profile = option.Open(default);
                Assert.Equal(0, profile.Read(0, 0, 1));
                return (Buffer: buffer, Opener: opener, Option: option, Profile: profile);
            });
            reader = Task.Run(() => state.Buffer.RawSource!.BorrowRaw(file =>
            {
                entered.TrySetResult();
                proceed.Task.GetAwaiter().GetResult();
                return file.Data.Length;
            }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Action release = WpfTestHost.Invoke(() => state.Opener.DetachForRetirement(view.ContentVersion));
            // Detachment revokes even cached profile reads before slow reader cleanup can start.
            await Task.Run(() =>
            {
                using (state.Profile)
                {
                    Assert.Throws<ObjectDisposedException>(() => state.Profile.Read(0, 0, 1));
                    Assert.Throws<ObjectDisposedException>(() => state.Option.Open(default));
                }
            }).WaitAsync(TimeSpan.FromSeconds(10));
            retirement = Task.Run(release);
            Task reuse = WpfTestHost.Invoke(() => state.Opener.ReleaseContentAsync(reuseBuffers: true));
            Assert.False(reuse.IsCompleted);
            proceed.TrySetResult();
            await reader.WaitAsync(TimeSpan.FromSeconds(10));
            await retirement.WaitAsync(TimeSpan.FromSeconds(10));
            await reuse.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Throws<ObjectDisposedException>(() => state.Buffer.RawSource!.BorrowRaw(file => file.Data.Length));
        }
        finally
        {
            proceed.TrySetResult();
            if (reader != null) await reader.WaitAsync(TimeSpan.FromSeconds(10));
            if (retirement != null) await retirement.WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(view.Dispose);
        }
    }

    [Theory]
    [InlineData(ImageViewSourceFormat.Png)]
    [InlineData(ImageViewSourceFormat.Tiff)]
    public async Task SharedArvrSnapshotExportPreservesSamplesWithoutReplayMetadataAfterViewCloses(ImageViewSourceFormat format)
    {
        ImageView view = await OpenMonochromeFixture();
        string directory = Path.Combine(Path.GetTempPath(), $"cv-image-snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string source = Path.Combine(directory, format == ImageViewSourceFormat.Png ? "source.png" : "source.tif");
        string rendered = Path.Combine(directory, "rendered.png");
        try
        {
            var snapshot = WpfTestHost.Invoke(() =>
            {
                var captured = view.CaptureSnapshotForBackgroundSave(false);
                view.Dispose();
                return Assert.IsType<ImageViewSnapshot>(captured);
            });
            await ImageView.SaveSnapshotExportsAsync(snapshot, new ImageViewSnapshotExportOptions
            {
                SourceFileName = source, SourceOptions = new() { Format = format },
                RenderedFileName = rendered, RenderedOptions = new() { Format = ImageViewSnapshotFormat.Png }
            });
            WpfTestHost.Invoke(() =>
            {
                foreach (string path in new[] { source, rendered })
                {
                    using var stream = File.OpenRead(path);
                    BitmapFrame frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    if (path != source)
                    {
                        Assert.True(ColorVisionTiffParameters.TryRead(frame.Metadata as BitmapMetadata, out var record));
                        Assert.Equal("display", record!.PixelRole);
                        Assert.Null(record.Calibration);
                        Assert.Null(record.PixelSha256);
                        Assert.NotNull(record.CalibrationSummary);
                        continue;
                    }
                    Assert.False(ColorVisionTiffParameters.TryRead(frame.Metadata as BitmapMetadata, out _));
                    Assert.Equal(PixelFormats.Gray16, frame.Format);
                    ushort[] samples = new ushort[4];
                    frame.CopyPixels(samples, 4, 0);
                    Assert.Equal(new ushort[] { 10, 20, 30, 40 }, samples);
                }
            });
        }
        finally
        {
            WpfTestHost.Invoke(view.Dispose);
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    internal static async Task SelectFileLayer(ImageView view, ImageLayerDescriptor layer)
    {
        if (layer.Kind == ImageLayerKind.Channel)
        {
            await ObserveChannelPresentation(view, () => view.ComboBoxLayers.SelectedItem = layer);
            return;
        }

        TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<ImageViewImageSourceLoadedEventArgs> sourceLoaded = (_, _) => loaded.TrySetResult();
        view.ImageSourceLoaded += sourceLoaded;
        try
        {
            view.ComboBoxLayers.SelectedItem = layer;
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { view.ImageSourceLoaded -= sourceLoaded; }
    }

    private static async Task ObserveChannelPresentation(ImageView view, Action select)
    {
        TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var descriptor = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(DrawCanvas));
        var canvas = view.EditorContext.ProcessingContext.ImageShow;
        EventHandler displayLoaded = (_, _) =>
        {
            if (view.Presentation.DisplaySource is BitmapSource source && (source.Format == PixelFormats.Gray8 || source.Format == PixelFormats.Gray16))
                loaded.TrySetResult();
        };
        descriptor.AddValueChanged(canvas, displayLoaded);
        try
        {
            select();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { descriptor.RemoveValueChanged(canvas, displayLoaded); }
    }

    private static async Task<ImageView> OpenMonochromeFixture()
    {
        ImageView view = WpfTestHost.Invoke(CreateView);
        BitmapSource pixels = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray16, null, new ushort[] { 10, 20, 30, 40 }, 4);
        pixels.Freeze();
        ColorCalibrationSnapshot snapshot = new()
        {
            Width = 2, Height = 2, RawBpp = 16, Channels = 1, TransformKind = 2,
            Coefficients = [2, 0, 0, 0, 0, 0, 0, 0, 0], Exposure = [1, 1, 1]
        };
        await WpfTestHost.Invoke(() => Publish(view, new(pixels, Parameters(pixels, snapshot, 1), "fixture.tif")));
        return view;
    }

    private sealed class BlockingCapability(bool block) : IImageContentCapability
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Activate() { }
        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            if (!block) return;
            Entered.TrySetResult();
            Continue.Task.GetAwaiter().GetResult();
        }
        public IEnumerable<IEditorTool> GetEditorTools() => [];
        public void OnEditorToolsActivated(EditorContext context) { }
        public void OnEditorToolsDeactivated(EditorContext context) { }
    }

    private static Task Publish(ImageView view, DecodedImageContent content)
    {
        view.Config.SetImageMetadata(ImageViewPropertyKeys.FilePath, content.FilePath, nameof(EmbeddedCalibratedImageTests), "fixture identity");
        return view.PublishDecodedImageContentAsync(content, content.Pixels, CancellationToken.None);
    }

    private static ColorVisionTiffParameters Parameters(BitmapSource pixels, ColorCalibrationSnapshot snapshot, int channels) => new()
    {
        Rows = pixels.PixelHeight, Cols = pixels.PixelWidth, Bpp = snapshot.RawBpp, PixelChannels = channels,
        PixelLayout = pixels.Format.ToString(), PixelSha256 = ColorVisionPixelBinding.ComputeSha256(pixels),
        PixelRole = "calibration-input", Calibration = JToken.FromObject(snapshot)
    };

    private static BitmapSource CreatePixels(int bits, int channels)
    {
        PixelFormat format = channels == 1 ? bits == 8 ? PixelFormats.Gray8 : PixelFormats.Gray16 : bits == 8 ? PixelFormats.Bgr24 : PixelFormats.Rgb48;
        int stride = 2 * channels * (bits / 8);
        byte[] data = new byte[stride * 2];
        for (int pixel = 0; pixel < 4; pixel++)
            for (int c = 0; c < channels; c++)
            {
                int logicalChannel = channels == 3 && bits == 8 ? 2 - c : c;
                data[(pixel * channels + c) * (bits / 8)] = (byte)((pixel + 1) * 10 + logicalChannel * 2);
            }
        BitmapSource pixels = BitmapSource.Create(2, 2, 96, 96, format, null, data, stride);
        pixels.Freeze();
        return pixels;
    }

    private static async Task AssertSignedPoiResults(ImageView view, CalibratedImageCapability capability)
    {
        Application app = Application.Current;
        var resources = new ResourceDictionary { ["InputElementBaseStyle"] = new Style(typeof(GridViewColumnHeader)) };
        app.Resources.MergedDictionaries.Add(resources);
        CVCIEShowConfig config = CVCIEShowConfig.Instance;
        bool previousClamp = config.ClampNonPositiveValues;
        var originalWindows = app.Windows.OfType<WindowCVCIE>().ToHashSet();
        // A detached view would fall back to the shared test application's main window.
        var owner = new Window { Content = view, ShowInTaskbar = false };
        try
        {
            new WindowInteropHelper(owner).EnsureHandle();
            config.ClampNonPositiveValues = false;
            view.ImageShow.AddVisual(new DVRectangle(new RectangleProperties { Rect = new Rect(0, 0, 1, 1) }));
            view.ImageShow.AddVisual(new DVRectangle(new RectangleProperties { Rect = new Rect(0, 0, 2, 2) }));

            await capability.ShowViewPoiAsync();

            var results = Assert.Single(app.Windows.OfType<WindowCVCIE>().Where(window => !originalWindows.Contains(window)));
            Assert.Same(owner, results.Owner);
            Assert.True(results.IsVisible);
            Assert.Equal(new[] { -2d, 2d }, results.PoiResultCIEYDatas.Select(result => result.Y));

            // An invisible mask still carries geometry. Stale layers must never contribute samples.
            results.Close();
            var image = view.EditorContext.ProcessingContext;
            var layer = new RasterizedPoiLayer([new(1, 1, "R1C1")], 1, image.DocumentInstanceId, image.ImageRevision, null);
            view.ImageShow.AddOverlayVisual(layer);
            view.ImageShow.AddOverlayVisual(new RasterizedPoiLayer([new(1, 1, "old")], 1, image.DocumentInstanceId, image.ImageRevision - 1, null));
            await capability.ShowViewPoiAsync();
            var mixed = Assert.Single(app.Windows.OfType<WindowCVCIE>(), w => !originalWindows.Contains(w));
            Assert.Equal(new[] { -2d, 2d, 6d }, mixed.PoiResultCIEYDatas.Select(result => result.Y));
            Assert.Equal("R1C1", mixed.PoiResultCIEYDatas[^1].Point.Name);
            mixed.Close();
            view.ImageShow.RemoveOverlayVisual(layer);
            await capability.ShowViewPoiAsync();
            var manual = Assert.Single(app.Windows.OfType<WindowCVCIE>(), w => !originalWindows.Contains(w));
            Assert.Equal(new[] { -2d, 2d }, manual.PoiResultCIEYDatas.Select(result => result.Y));
        }
        finally
        {
            foreach (WindowCVCIE window in app.Windows.OfType<WindowCVCIE>().Where(window => !originalWindows.Contains(window)).ToArray())
                window.Close();

            owner.Content = null;
            owner.Close();
            config.ClampNonPositiveValues = previousClamp;
            app.Resources.MergedDictionaries.Remove(resources);
        }
    }

    private static ImageView CreateView()
    {
        Application app = Application.Current;
        app.Resources["TextBox.Small"] = new Style(typeof(TextBox));
        app.Resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        app.Resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        app.Resources["ToolBarImage"] = new Style(typeof(Image));
        app.Resources["BaseStyle"] = new Style(typeof(Control));
        app.Resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        app.Resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
        ImageView view = new();
        view.IEditorToolFactory.IEditorTools.Clear();
        view.RegisterImageContentProvider(new CalibratedImageContentProvider());
        return view;
    }
}

