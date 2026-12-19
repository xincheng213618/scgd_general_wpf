using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Tif;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.Core;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.POI;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.ImageEditor.Layers;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit.Abstractions;

namespace ColorVision.UI.Tests;

public sealed class ImageOpenCompletionContractTests(ITestOutputHelper output)
{

    [Fact]
    public async Task LargeRgb48TiffReleasesTheDecoderStreamAndPublishesEditablePixels()
    {
        const int width = 2049, height = 701, stride = width * 6;
        const string title = "RGB48 streaming fixture";
        byte[] expected = new byte[stride * height];
        for (int index = 0; index < expected.Length; index++) expected[index] = (byte)(index + (index >> 8));
        string path = Path.Combine(Path.GetTempPath(), $"colorvision-rgb48-open-{Guid.NewGuid():N}.tiff");
        ImageView? view = null;
        try
        {
            await WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                BitmapSource source = BitmapSource.Create(width, height, 144, 120, PixelFormats.Rgb48, null, expected, stride);
                BitmapMetadata metadata = new("tiff") { Title = title };
                TiffBitmapEncoder encoder = new() { Compression = TiffCompressOption.Lzw };
                encoder.Frames.Add(BitmapFrame.Create(source, null, metadata, null));
                using (FileStream file = File.Create(path)) encoder.Save(file);

                view = new ImageView { EnableEditorImageServices = false };
                view.OpenImage(path);
                return view.ImageOpenCompletion;
            });

            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            WpfTestHost.Invoke(() =>
            {
                var display = Assert.IsType<WriteableBitmap>(view!.ViewBitmapSource);
                Assert.False(display.IsFrozen);
                Assert.Equal(PixelFormats.Rgb48, display.Format);
                Assert.Equal(title, view.Config.GetProperties<string>(ImageViewPropertyKeys.ImageTitle));
                Assert.Same(display, view.ImageContent!.Pixels);
                byte[] actual = new byte[expected.Length];
                display.CopyPixels(actual, stride, 0);
                Assert.True(actual.AsSpan().SequenceEqual(expected));
            });
        }
        finally
        {
            if (view != null) WpfTestHost.Invoke(view.Dispose);
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(".cvraw")]
    [InlineData(".cvcie")]
    public async Task AlreadyCancelledCvOpenPreservesCurrentContentAndReportsCancellation(string extension)
    {
        ImageView? view = null;
        ColorVision.Engine.Media.CVRawOpen? opener = null;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                view = new ImageView();
                view.SetImageSource(new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray8, null));
                opener = new(view.EditorContext);
                opener.AttachLiveCvcie(view, 2, 2, 32, 1, new byte[16], [1]);
            });
            Task completion = WpfTestHost.Invoke(() => opener!.OpenImageAsync(view!.EditorContext, "unused" + extension, cancellation.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
            Assert.True(completion.IsCanceled);
            WpfTestHost.Invoke(() =>
            {
                Assert.Same(opener, view!.ImageContentCapability);
                Assert.True(view.Config.GetProperties<bool>("IsCVCIE"));
            });
        }
        finally { if (view != null) WpfTestHost.Invoke(view.Dispose); }
    }

    [Fact]
    public async Task CvciePublicationAfterPathChangesReportsCancellationWithoutLoadingOldPixels()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-cancel-publication-{Guid.NewGuid():N}.cvcie");
        ImageView? view = null;
        Task completion = Task.CompletedTask;
        int loaded = 0;
        try
        {
            using CVCIEFile file = new()
            {
                Version = 1, FileExtType = CVType.CIE, Rows = 2, Cols = 2, Bpp = 32, Channels = 1,
                Exp = [1], Data = new float[] { 1, 2, 3, 4 }.SelectMany(BitConverter.GetBytes).ToArray()
            };
            Assert.True(CVFileUtil.WriteCIEFile(path, file));
            WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                view = new ImageView();
                view.ImageSourceLoaded += (_, _) => loaded++;
                view.Config.SetImageMetadata(ImageViewPropertyKeys.FilePath, path, nameof(ImageOpenCompletionContractTests), "initial target");
                completion = new ColorVision.Engine.Media.CVRawOpen(view.EditorContext).OpenImageAsync(view.EditorContext, path);
                // Publication needs this dispatcher, so the path is guaranteed to change before it can run.
                view.Config.SetImageMetadata(ImageViewPropertyKeys.FilePath, path + ".replacement", nameof(ImageOpenCompletionContractTests), "replacement target");
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(completion.IsCanceled);
            WpfTestHost.Invoke(() =>
            {
                Assert.Null(view!.ViewBitmapSource);
                Assert.Null(view.ImageContentCapability);
                Assert.Equal(0, loaded);
            });
        }
        finally
        {
            if (view != null) WpfTestHost.Invoke(view.Dispose);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task DiskCvcieSharesPendingMeasurementAndCancelsItOnContentRetirement()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-measurement-{Guid.NewGuid():N}.cvcie");
        ImageView? view = null;
        try
        {
            WriteCvcieMeasurementFixture(path, firstValue: 1);
            CVRawOpen opener = WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                view = new ImageView();
                return new CVRawOpen(view.EditorContext);
            });
            Task Open() => WpfTestHost.Invoke(() =>
            {
                view!.Config.SetImageMetadata(ImageViewPropertyKeys.FilePath, path, nameof(ImageOpenCompletionContractTests), "measurement target");
                return opener.OpenImageAsync(view.EditorContext, path);
            });
            await Open().WaitAsync(TimeSpan.FromSeconds(10));
            object sync = typeof(CalibratedImageCapability).GetField("_bufferSync", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(opener)!;
            Task<PoiMeasurementBuffer> old = WpfTestHost.Invoke(() =>
            {
                lock (sync) // Hold publication until the UI retires the measurement source.
                {
                    Task<PoiMeasurementBuffer> first = opener.PrepareMeasurementAsync().AsTask();
                    Assert.False(first.IsCompleted);
                    Assert.Same(first, opener.PrepareMeasurementAsync().AsTask());
                    view!.AttachImageContentCapability(null);
                    return first;
                }
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old.WaitAsync(TimeSpan.FromSeconds(10)));

            await Open().WaitAsync(TimeSpan.FromSeconds(10));
            PoiMeasurementBuffer buffer = await WpfTestHost.Invoke(() => opener.PrepareMeasurementAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(buffer, await WpfTestHost.Invoke(() => opener.PrepareMeasurementAsync().AsTask()));
            PoiMeasurementResult point = WpfTestHost.Invoke(() => PoiMeasurementService.CalculateRaw(
                buffer, [new(1, 0, 1, 1, PoiMeasurementShape.Point)])[0]);
            Assert.Equal((2f, 6f, 10f), (point.X, point.Y, point.Z));
        }
        finally
        {
            if (view != null) WpfTestHost.Invoke(view.Dispose);
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DiskCvcieRejectsNewPixelsAtTheSamePathUntilReopened(bool measurementWasLoaded, bool layerWasCached)
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-measurement-revision-{Guid.NewGuid():N}.cvcie");
        ImageView? view = null;
        CvcieDisplayMode originalMode = WpfTestHost.Invoke(() => CvcieDisplayConfig.Current.DisplayMode);
        try
        {
            WriteCvcieMeasurementFixture(path, firstValue: 1);
            CvcieFileRevision originalRevision = CvcieFileRevision.Capture(path);
            CVRawOpen opener = WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                if (layerWasCached) CvcieDisplayConfig.Current.EnableTrueColor = true;
                view = new ImageView();
                return new CVRawOpen(view.EditorContext);
            });
            Task Open() => WpfTestHost.Invoke(() =>
            {
                view!.Config.SetImageMetadata(ImageViewPropertyKeys.FilePath, path, nameof(ImageOpenCompletionContractTests), "measurement target");
                return opener.OpenImageAsync(view.EditorContext, path);
            });
            await Open().WaitAsync(TimeSpan.FromSeconds(10));
            var controller = WpfTestHost.Invoke(() => (CvRawLayerController)typeof(ImageView)
                .GetField("_layerController", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!);
            ImageLayerDescriptor layer = controller.Layers.Single(item => item.Id == "cie-x");
            if (layerWasCached)
            {
                ImageLayerDescriptor initial = WpfTestHost.Invoke(() => view!.SelectedLayer!);
                Assert.Equal("cie-srgb", initial.Id);
                ImageSource before = WpfTestHost.Invoke(() => view!.ViewBitmapSource);
                await WpfTestHost.Invoke(() => controller.SelectLayerAsync(layer)).WaitAsync(TimeSpan.FromSeconds(10));
                WpfTestHost.Invoke(() => Assert.NotSame(before, view!.ViewBitmapSource));
                await WpfTestHost.Invoke(() => controller.SelectLayerAsync(initial)).WaitAsync(TimeSpan.FromSeconds(10));
            }
            PoiMeasurementBuffer? originalMeasurements = measurementWasLoaded
                ? await WpfTestHost.Invoke(() => opener.PrepareMeasurementAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10))
                : null;
            var old = WpfTestHost.Invoke(() =>
            {
                var profile = view!.EditorContext.ProcessingContext.ProfileMeasurementSources!.Single(option => option.Name == "CIE XYZ");
                return (Profile: profile, Bitmap: view.ViewBitmapSource, Layer: view.SelectedLayer);
            });

            WriteCvcieMeasurementFixture(path, firstValue: 101);
            File.SetLastWriteTimeUtc(path, originalRevision.LastWriteTimeUtc.AddMinutes(-5));
            Assert.Equal(originalRevision.Length, new FileInfo(path).Length);

            PoiMeasurementPoint[] points = [new(1, 0, 1, 1, PoiMeasurementShape.Point)];
            if (originalMeasurements != null)
            {
                PoiMeasurementBuffer retained = await WpfTestHost.Invoke(() => opener.PrepareMeasurementAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Same(originalMeasurements, retained);
                PoiMeasurementResult original = WpfTestHost.Invoke(() => PoiMeasurementService.CalculateRaw(retained, points)[0]);
                Assert.Equal((2f, 6f, 10f), (original.X, original.Y, original.Z));
            }
            else
            {
                await Assert.ThrowsAsync<CvcieFileChangedException>(() => WpfTestHost.Invoke(() => opener.PrepareMeasurementAsync().AsTask()));
            }
            Assert.Throws<CvcieFileChangedException>(() => old.Profile.Open(default));
            await WpfTestHost.Invoke(() => controller.SelectLayerAsync(layer)).WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(() =>
            {
                Assert.Same(old.Bitmap, view!.ViewBitmapSource);
                Assert.Same(old.Layer, view.SelectedLayer);
            });

            await Open().WaitAsync(TimeSpan.FromSeconds(10));
            PoiMeasurementBuffer reopened = await WpfTestHost.Invoke(() => opener.PrepareMeasurementAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
            PoiMeasurementResult point = WpfTestHost.Invoke(() => PoiMeasurementService.CalculateRaw(reopened, points)[0]);
            Assert.Equal((102f, 106f, 110f), (point.X, point.Y, point.Z));
        }
        finally
        {
            WpfTestHost.Invoke(() =>
            {
                view?.Dispose();
                CvcieDisplayConfig.Current.DisplayMode = originalMode;
            });
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CacheOnlyCvRawOpensWithPixelsAndSerializedLengthWithoutADiskFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"colorvision-cache-only-open-{Guid.NewGuid():N}.cvraw");
        bool cacheWasEnabled = CVFileReadCache.IsEnabled;
        int previousMaximumEntries = CVFileReadCache.MaximumEntries;
        ImageView? view = null;
        CVRawOpen? opener = null;
        int loadedCount = 0;
        byte[] samples = [5, 11, 19, 29, 47, 71];
        try
        {
            CVFileReadCache.Release();
            CVFileReadCache.IsEnabled = true;
            CVFileReadCache.MaximumEntries = 1;
            using CVCIEFile raw = new()
            {
                Version = 1, FileExtType = CVType.Raw, Rows = 2, Cols = 3, Bpp = 8, Channels = 1,
                Exp = [1], Data = samples,
            };
            Assert.True(CVFileUtil.WriteCVRaw(path, raw, CVFileSaveMode.MemoryOnly));
            Assert.False(File.Exists(path));
            long cachedLength = Assert.NotNull(CVFileReadCache.GetCachedLength(path));
            Assert.True(cachedLength > samples.Length);

            Task completion = WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                view = new ImageView { EnableEditorImageServices = false };
                opener = new CVRawOpen(view.EditorContext);
                view.IEditorToolFactory.IImageOpens[".cvraw"] = opener;
                view.ImageSourceLoaded += (_, _) => loadedCount++;
                view.OpenImage(path);
                return view.ImageOpenCompletion;
            });
            await completion.WaitAsync(TimeSpan.FromSeconds(10));

            WpfTestHost.Invoke(() =>
            {
                BitmapSource source = Assert.IsAssignableFrom<BitmapSource>(view!.ViewBitmapSource);
                Assert.Equal((3, 2), (source.PixelWidth, source.PixelHeight));
                Assert.Equal(PixelFormats.Gray8, source.Format);
                byte[] pixels = new byte[samples.Length];
                source.CopyPixels(pixels, 3, 0);
                Assert.Equal(samples, pixels);
                Assert.Equal(1, loadedCount);
                Assert.Same(opener, view.EditorContext.IImageOpen);
                Assert.Same(opener, view.ImageContentCapability);
                Assert.Equal(path, view.Config.FilePath);
                Assert.Equal(path, view.Config.GetProperties<string>(ImageViewPropertyKeys.FileSource));
                Assert.Equal(Path.GetFileName(path), view.Config.GetProperties<string>(ImageViewPropertyKeys.FileName));
                Assert.Equal(cachedLength, view.Config.GetProperties<long>(ImageViewPropertyKeys.FileSize));
                Assert.False(view.Config.Properties.ContainsKey(ImageViewPropertyKeys.FileCreationTime));
                Assert.False(view.Config.Properties.ContainsKey(ImageViewPropertyKeys.FileModifiedTime));
            });
            Assert.False(File.Exists(path));
        }
        finally
        {
            try
            {
                if (view != null)
                {
                    Task retirement = WpfTestHost.Invoke(() => { view.Dispose(); return view.PendingContentRelease; });
                    await retirement.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            finally
            {
                CVFileReadCache.Release();
                CVFileReadCache.MaximumEntries = previousMaximumEntries;
                CVFileReadCache.IsEnabled = cacheWasEnabled;
                File.Delete(path);
            }
        }
    }

    private static void WriteCvcieMeasurementFixture(string path, int firstValue, string? sourcePath = null)
    {
        using CVCIEFile file = new()
        {
            Version = 2, FileExtType = CVType.CIE, Rows = 2, Cols = 2, Bpp = 32, Channels = 3,
            SrcFileName = sourcePath ?? string.Empty,
            Exp = [1, 1, 1], Data = Enumerable.Range(firstValue, 12).SelectMany(value => BitConverter.GetBytes((float)value)).ToArray()
        };
        Assert.True(CVFileUtil.WriteCIEFile(path, file));
    }

    [Fact]
    public async Task LargeDiskCvcieWithoutOriginalOpensEditableYAndRetainsRawMeasurement()
    {
        const int width = 4097, height = 2049;
        const long planeBytes = (long)width * height * sizeof(float);
        string path = Path.Combine(Path.GetTempPath(), $"cv-large-gray-{Guid.NewGuid():N}.cvcie");
        TimeSpan timeout = TimeSpan.FromSeconds(20);
        ImageView? view = null;
        CVRawOpen? opener = null;
        int loadedCount = 0;
        CvcieDisplayMode originalMode = WpfTestHost.Invoke(() => CvcieDisplayConfig.Current.DisplayMode);
        try
        {
            using CVCIEFile file = new()
            {
                Version = 2, FileExtType = CVType.CIE, Cols = width, Rows = height,
                Bpp = 32, Channels = 3, Exp = [1, 1, 1],
            };
            Assert.True(CVFileUtil.WriteCIEFile(path, file, 3 * planeBytes, stream =>
            {
                byte[] row = new byte[width * sizeof(float)];
                Span<float> samples = MemoryMarshal.Cast<byte, float>(row.AsSpan());
                for (int channel = 0; channel < 3; channel++)
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                        samples[x] = channel == 1 ? GrayValue(x, y) + 10f : channel + 1f;
                    stream.Write(row);
                }
            }));

            Task opening = WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                CvcieDisplayConfig.Current.DisplayMode = CvcieDisplayMode.Source;
                view = new ImageView { EnableEditorImageServices = false };
                opener = new CVRawOpen(view.EditorContext);
                view.IEditorToolFactory.IImageOpens[".cvcie"] = opener;
                view.ImageSourceLoaded += (_, _) => loadedCount++;
                view.OpenImage(path);
                return view.ImageOpenCompletion;
            });
            await opening.WaitAsync(timeout);

            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(1, loadedCount);
                Assert.Equal("cie-y", view!.SelectedLayer?.Id);
                var bitmap = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                Assert.Equal(PixelFormats.Gray8, bitmap.Format);
                Assert.False(bitmap.IsFrozen);
                Assert.Equal((width, height), (bitmap.PixelWidth, bitmap.PixelHeight));
                Assert.Same(bitmap, view.Presentation.DisplaySource);
                byte[] pixels = new byte[width * height];
                bitmap.CopyPixels(pixels, width, 0);
                byte[] expected = new byte[width];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++) expected[x] = GrayValue(x, y);
                    Assert.True(pixels.AsSpan(y * width, width).SequenceEqual(expected), $"Unexpected Y display pixels in row {y}.");
                }
            });

            PoiMeasurementPoint point = new(width - 1, height - 1, 1, 1, PoiMeasurementShape.Point);
            CvcieProbeResult probe = Assert.IsType<CvcieProbeResult>(await WpfTestHost.Invoke(() =>
                opener!.CalculateProbeAsync(point, CancellationToken.None).AsTask()).WaitAsync(timeout));
            Assert.Equal(3, probe.Channels);
            Assert.Equal(GrayValue(width - 1, height - 1) + 10f, probe.Measurement.Y);
        }
        finally
        {
            try
            {
                Task retirement = WpfTestHost.Invoke(() =>
                {
                    view?.Dispose();
                    CvcieDisplayConfig.Current.DisplayMode = originalMode;
                    return view?.PendingContentRelease ?? Task.CompletedTask;
                });
                await retirement.WaitAsync(timeout);
            }
            finally { File.Delete(path); }
        }

        static byte GrayValue(int x, int y) => (byte)((x * 7 + y * 13) % 256);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task LargeRgb48RawOpenReusesMutableDisplayAndPreservesNativeLease(bool? previousFrozen, bool cacheEnabled)
    {
        const int width = 2049, height = 683, channels = 3;
        const int rowBytes = width * channels * sizeof(ushort), pixelBytes = rowBytes * height;
        const int firstSeed = 123, secondSeed = 20000;
        string prefix = Path.Combine(Path.GetTempPath(), $"colorvision-large-raw-{Guid.NewGuid():N}");
        string firstPath = prefix + "-first.cvraw";
        string secondPath = prefix + "-second.cvraw";
        ImageView? view = null;
        System.Windows.Window? host = null;
        System.Windows.Window? previousMainWindow = null;
        CVRawOpen? opener = null;
        WriteableBitmap? previousDisplay = null;
        ImageFrameLease? oldLease = null;
        int loadedCount = 0;
        bool sourceHeldAtPublication = false;
        bool originalCacheEnabled = CVFileReadCache.IsEnabled;
        Matrix viewport = new(1.375, 0, 0, 1.375, -37, 21);
        TimeSpan testWait = TimeSpan.FromSeconds(10);
        try
        {
            CVFileReadCache.IsEnabled = false;
            WriteFixture(firstPath, firstSeed);
            WriteFixture(secondPath, secondSeed);
            CVFileReadCache.IsEnabled = cacheEnabled;
            Assert.Null(CVFileReadCache.GetCachedLength(firstPath));
            Task firstOpen = WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                view = new ImageView { EnableEditorImageServices = false };
                if (previousFrozen is bool freeze)
                {
                    previousDisplay = new WriteableBitmap(width, height, 144, 120, freeze ? PixelFormats.Rgb48 : PixelFormats.Gray16, null);
                    if (freeze) previousDisplay.Freeze();
                    view.SetImageSource(previousDisplay);
                }
                opener = new CVRawOpen(view.EditorContext);
                view.IEditorToolFactory.IImageOpens[".cvraw"] = opener;
                view.ImageSourceLoaded += (_, _) =>
                {
                    loadedCount++;
                    if (cacheEnabled || loadedCount != 1) return;
                    try { using var exclusive = new FileStream(firstPath, FileMode.Open, FileAccess.Read, FileShare.None); }
                    catch (IOException) { sourceHeldAtPublication = true; }
                };
                previousMainWindow = Application.Current.MainWindow;
                host = new System.Windows.Window
                {
                    Content = view, Width = 640, Height = 480, Left = -30000, Top = -30000,
                    ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                };
                host.Show();
                host.UpdateLayout();
                view.OpenImage(firstPath);
                return view.ImageOpenCompletion;
            });
            await firstOpen.WaitAsync(testWait);
            if (cacheEnabled)
            {
                Assert.Equal(new FileInfo(firstPath).Length, CVFileReadCache.GetCachedLength(firstPath));
                Assert.Equal(0, CVFileReadCache.GetSnapshot().ActiveReaders);
            }
            else
            {
                Assert.True(sourceHeldAtPublication);
                using var exclusive = new FileStream(firstPath, FileMode.Open, FileAccess.Read, FileShare.None);
            }

            byte[] pixels = new byte[pixelBytes];
            WriteableBitmap original = WpfTestHost.Invoke(() =>
            {
                Assert.Equal(1, loadedCount);
                var display = Assert.IsType<WriteableBitmap>(view!.ViewBitmapSource);
                Assert.NotSame(previousDisplay, display);
                Assert.Same(display, view.Presentation.DisplaySource);
                AssertBitmap(display, firstSeed, pixels);
                oldLease = Assert.IsType<ImageFrameLease>(view.AcquireImageFrame());
                view.Zoombox1.RestoreView(viewport);
                Assert.Null(ReadRawBuffer(opener!));
                return display;
            });

            Task secondOpen = WpfTestHost.Invoke(() =>
            {
                view!.OpenImage(secondPath);
                return view.ImageOpenCompletion;
            });
            await secondOpen.WaitAsync(testWait);
            WpfTestHost.Invoke(() =>
            {
                host!.UpdateLayout();
                Assert.Equal(2, loadedCount);
                Assert.Same(opener, view!.EditorContext.IImageOpen);
                byte[]? nextRawBuffer = ReadRawBuffer(opener!);
                if (cacheEnabled) Assert.Null(nextRawBuffer);
                else AssertSamples(Assert.IsType<byte[]>(nextRawBuffer), secondSeed, rgb: false);
                Assert.Equal(viewport, view.Zoombox1.ContentMatrix);
                Assert.Equal(rowBytes, view.Config.GetProperties<int>(ImageViewPropertyKeys.Stride));

                var next = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                Assert.Same(original, next);
                Assert.Same(next, view.Presentation.DisplaySource);
                AssertBitmap(next, secondSeed, pixels);
                Assert.False(view.IsCurrentImageRevision(oldLease!.Revision));
                if (previousDisplay != null)
                {
                    Assert.Equal(previousFrozen, previousDisplay.IsFrozen);
                    byte[] previousPixel = new byte[channels * sizeof(ushort)];
                    previousDisplay.CopyPixels(new Int32Rect(width - 1, height - 1, 1, 1), previousPixel, previousPixel.Length, 0);
                    Assert.All(previousPixel, value => Assert.Equal(0, value));
                }
            });

            HImage frame = oldLease!.Image;
            Assert.Equal((width, height, channels, 16, rowBytes), (frame.cols, frame.rows, frame.channels, frame.depth, frame.stride));
            Marshal.Copy(frame.pData, pixels, 0, pixels.Length);
            AssertSamples(pixels, firstSeed, rgb: true);

            if (previousFrozen == false)
            {
                Task thirdOpen = WpfTestHost.Invoke(() =>
                {
                    view!.SetDisplayLayerSource(previousDisplay!);
                    view.OpenImage(firstPath);
                    return view.ImageOpenCompletion;
                });
                await thirdOpen.WaitAsync(testWait);
                WpfTestHost.Invoke(() =>
                {
                    Assert.Null(ReadRawBuffer(opener!));
                    AssertBitmap(Assert.IsType<WriteableBitmap>(view!.ViewBitmapSource), firstSeed, pixels);
                });
            }
        }
        finally
        {
            oldLease?.Dispose();
            try
            {
                Task retirement = WpfTestHost.Invoke(() =>
                {
                    if (host != null)
                    {
                        host.Close();
                        Application.Current.MainWindow = previousMainWindow;
                    }
                    view?.Dispose();
                    return view?.PendingContentRelease ?? Task.CompletedTask;
                });
                await retirement.WaitAsync(testWait);
            }
            finally
            {
                if (cacheEnabled && originalCacheEnabled) CVFileReadCache.Release();
                CVFileReadCache.IsEnabled = originalCacheEnabled;
                File.Delete(firstPath);
                File.Delete(secondPath);
            }
        }

        static ushort Sample(int pixel, int channel, int seed) => (ushort)(seed + channel * 10000 + pixel % 8191);

        static void WriteFixture(string path, int seed)
        {
            using CVCIEFile raw = new()
            {
                Version = 2, FileExtType = CVType.Raw, Rows = height, Cols = width,
                Bpp = 16, Channels = channels, Exp = [1, 1, 1],
            };
            Assert.True(CVFileUtil.WriteCVRaw(path, raw, pixelBytes, stream =>
            {
                byte[] row = new byte[rowBytes];
                Span<ushort> samples = MemoryMarshal.Cast<byte, ushort>(row.AsSpan());
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    for (int channel = 0; channel < channels; channel++)
                        samples[x * channels + channel] = Sample(y * width + x, channel, seed);
                    stream.Write(row);
                }
            }));
        }

        static void AssertBitmap(WriteableBitmap bitmap, int seed, byte[] pixels)
        {
            Assert.False(bitmap.IsFrozen);
            Assert.Equal(PixelFormats.Rgb48, bitmap.Format);
            Assert.Equal((width, height, 96d, 96d), (bitmap.PixelWidth, bitmap.PixelHeight, bitmap.DpiX, bitmap.DpiY));
            Assert.True(bitmap.BackBufferStride > rowBytes);
            bitmap.CopyPixels(pixels, rowBytes, 0);
            AssertSamples(pixels, seed, rgb: true);
        }

        static void AssertSamples(byte[] pixels, int seed, bool rgb)
        {
            Assert.Equal(pixelBytes, pixels.Length);
            ReadOnlySpan<ushort> samples = MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan());
            for (int pixel = 0; pixel < width * height; pixel++)
            for (int channel = 0; channel < channels; channel++)
            {
                ushort expected = Sample(pixel, rgb ? channels - 1 - channel : channel, seed);
                ushort actual = samples[pixel * channels + channel];
                if (actual != expected) Assert.Fail($"Pixel {pixel}, channel {channel}: expected {expected}, found {actual}.");
            }
        }
    }

    [Theory]
    [InlineData(4096, 1, 8)]
    [InlineData(4097, 1, 16)]
    [InlineData(4097, 3, 8)]
    public async Task StagedRawBitmapCancellationStopsBeforeReadingTheNextBlock(int width, int channels, int bits)
    {
        PixelFormat format = channels == 3 ? PixelFormats.Bgr24 : bits == 16 ? PixelFormats.Gray16 : PixelFormats.Gray8;
        const int height = 1025;
        int rowBytes = width * channels * (bits / 8);
        int reads = 0;
        using var stop = new CancellationTokenSource();
        Task<WriteableBitmap> prepared = WpfTestHost.Invoke(() => MediaHelper.PrepareRawDisplayAsync((destination, offset, token) =>
        {
            Interlocked.Increment(ref reads);
            Assert.False(token.IsCancellationRequested);
            Assert.Equal(0L, offset);
            Assert.Equal(MediaHelper.RawDisplayStagingBytes / rowBytes * rowBytes, destination.Length);
            destination.Fill(79);
            stop.Cancel();
        }, width, height, format, stop.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepared.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, reads);
    }

    private static byte[]? ReadRawBuffer(CVRawOpen opener)
    {
        var raw = Assert.IsType<CvRawPixelBuffer>(typeof(CalibratedImageCapability)
            .GetField("_rawPixels", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(opener));
        return (byte[]?)typeof(CvRawPixelBuffer)
            .GetField("pixels", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(raw);
    }

    [Fact]
    public async Task LargeCvcieLayerSwitchPreservesPreviousDisplayAndNativeLease()
    {
        const int width = 4097, height = 2048, pixelCount = width * height;
        string path = Path.Combine(Path.GetTempPath(), $"colorvision-large-cie-layer-{Guid.NewGuid():N}.cvcie");
        ImageView? view = null;
        ImageFrameLease? oldLease = null;
        CvcieDisplayMode originalMode = WpfTestHost.Invoke(() => CvcieDisplayConfig.Current.DisplayMode);
        int loadedCount = 0;
        TimeSpan testWait = TimeSpan.FromSeconds(10);
        try
        {
            using CVCIEFile file = new()
            {
                Version = 2, FileExtType = CVType.CIE, Rows = height, Cols = width,
                Bpp = 32, Channels = 3, Exp = [1, 1, 1],
            };
            Assert.True(CVFileUtil.WriteCIEFile(path, file, 3L * pixelCount * sizeof(float), stream =>
            {
                byte[] row = new byte[width * sizeof(float)];
                Span<float> samples = MemoryMarshal.Cast<byte, float>(row.AsSpan());
                for (int channel = 0; channel < 3; channel++)
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++) samples[x] = ExpectedGray(y * width + x, channel) - 128;
                    stream.Write(row);
                }
            }));

            Task opened = WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                CvcieDisplayConfig.Current.EnableTrueColor = false;
                view = new ImageView { EnableEditorImageServices = false };
                view.IEditorToolFactory.IImageOpens[".cvcie"] = new CVRawOpen(view.EditorContext);
                view.ImageSourceLoaded += (_, _) => loadedCount++;
                view.OpenImage(path);
                return view.ImageOpenCompletion;
            });
            await opened.WaitAsync(testWait);

            byte[] pixels = new byte[pixelCount];
            var (original, controller) = WpfTestHost.Invoke(() =>
            {
                Assert.Equal(1, loadedCount);
                Assert.Equal("cie-y", view!.SelectedLayer?.Id);
                var initial = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                AssertPlane(initial, 1, pixels);
                oldLease = Assert.IsType<ImageFrameLease>(view.AcquireImageFrame());
                var layers = Assert.IsType<CvRawLayerController>(typeof(ImageView)
                    .GetField("_layerController", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(view));
                return (initial, layers);
            });

            ImageLayerDescriptor xLayer = controller.Layers.Single(layer => layer.Id == "cie-x");
            await WpfTestHost.Invoke(() => controller.SelectLayerAsync(xLayer)).WaitAsync(testWait);
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(2, loadedCount);
                var selected = Assert.IsType<WriteableBitmap>(view!.ViewBitmapSource);
                Assert.NotSame(original, selected);
                AssertPlane(selected, 0, pixels);
                AssertPlane(original, 1, pixels);
                Assert.False(view.IsCurrentImageRevision(oldLease!.Revision));

                var cache = Assert.IsAssignableFrom<object>(typeof(CvRawLayerController)
                    .GetField("_channelCache", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(controller));
                var cached = Assert.IsAssignableFrom<BitmapSource>(cache.GetType().GetProperty("Bitmap")?.GetValue(cache));
                Assert.True(cached.IsFrozen);
                Assert.NotSame(cached, selected);
                var firstPixel = new Int32Rect(0, 0, 1, 1);
                selected.WritePixels(firstPixel, new byte[] { 123 }, 1, 0);
                byte[] sample = new byte[1];
                cached.CopyPixels(firstPixel, sample, 1, 0);
                Assert.Equal(ExpectedGray(0, 0), sample[0]);
                Assert.Equal(2, loadedCount);
            });

            HImage oldFrame = oldLease!.Image;
            Assert.Equal((width, height, width), (oldFrame.cols, oldFrame.rows, oldFrame.stride));
            Marshal.Copy(oldFrame.pData, pixels, 0, pixels.Length);
            AssertPixels(pixels, 1);
        }
        finally
        {
            oldLease?.Dispose();
            try
            {
                Task retirement = WpfTestHost.Invoke(() =>
                {
                    view?.Dispose();
                    CvcieDisplayConfig.Current.DisplayMode = originalMode;
                    return view?.PendingContentRelease ?? Task.CompletedTask;
                });
                await retirement.WaitAsync(testWait);
            }
            finally { File.Delete(path); }
        }

        static byte ExpectedGray(int index, int channel) => (byte)((index * (channel * 2 + 1) + channel * 37) & 255);

        static void AssertPlane(WriteableBitmap bitmap, int channel, byte[] pixels)
        {
            Assert.False(bitmap.IsFrozen);
            Assert.Equal(PixelFormats.Gray8, bitmap.Format);
            Assert.Equal((width, height), (bitmap.PixelWidth, bitmap.PixelHeight));
            bitmap.CopyPixels(pixels, width, 0);
            AssertPixels(pixels, channel);
        }

        static void AssertPixels(byte[] pixels, int channel)
        {
            for (int index = 0; index < pixels.Length; index++)
            {
                byte expected = ExpectedGray(index, channel);
                if (pixels[index] != expected) Assert.Fail($"Channel {channel}, pixel {index}: expected {expected}, found {pixels[index]}.");
            }
        }
    }

    [Theory]
    [InlineData(1, 1u)]
    [InlineData(3, 2u)]
    public async Task DiskCvcieProbesMatchInMemoryGeometryWithoutRetainingPixels(int channels, uint version)
    {
        const int width = 43, height = 32;
        string path = Path.Combine(Path.GetTempPath(), $"colorvision-disk-probe-{Guid.NewGuid():N}.cvcie");
        byte[] pixels = new byte[width * height * channels * sizeof(float)];
        FillFixture(pixels, channels, changed: false);
        ImageView? view = null;
        CVRawOpen? opener = null;
        FieldInfo measurementBuffer = typeof(CalibratedImageCapability).GetField("_measurementBuffer", BindingFlags.NonPublic | BindingFlags.Instance)!;
        PoiMeasurementPoint[] points =
        [
            new(0, 0, 1, 1, PoiMeasurementShape.Point),
            new(20, 16, 1, 1, PoiMeasurementShape.Point),
            new(20, 16, 5, 5, PoiMeasurementShape.Circle),
            new(20, 16, 6, 6, PoiMeasurementShape.Circle),
            new(20, 16, 5, 7, PoiMeasurementShape.Rect),
            new(20, 16, 6, 4, PoiMeasurementShape.Rect),
            // Translating this ellipse's center can add a sample at X=17, Y=10 due to floating-point rounding.
            new(20, 16, 10, 15, PoiMeasurementShape.Ellipse),
            new(0, 0, 6, 6, PoiMeasurementShape.Circle),
            new(width - 1, height - 1, 6, 5, PoiMeasurementShape.Rect),
            new(width - 1, 0, 7, 4, PoiMeasurementShape.Ellipse),
        ];
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        try
        {
            WriteFixture();
            using (FileStream stream = File.OpenRead(path))
            {
                int headerEnd = CVFileUtil.ReadCIEFileHeader(stream, out CVCIEFile header);
                using (header)
                    Assert.NotEqual(0L, CvcieDiskPixels.Locate(stream, header, headerEnd, pixels.Length, requireExactLength: true).Offset % sizeof(float));
            }
            CvcieFileRevision revision = CvcieFileRevision.Capture(path);
            await OpenAsync(clear: false).WaitAsync(timeout);
            using var reference = new PoiMeasurementBuffer(pixels, width, height, 32, channels);
            PoiMeasurementResult[] expected = PoiMeasurementService.Calculate(reference, points);
            Assert.NotEqual(expected[2], expected[4]);
            if (channels == 1) Assert.True(expected[0].Y < 0);
            else Assert.Equal(0.000001f, expected[0].X);
            for (int i = 0; i < points.Length; i++)
            {
                CvcieProbeResult result = Assert.IsType<CvcieProbeResult>(await ProbeAsync(points[i]).WaitAsync(timeout));
                Assert.Equal(channels, result.Channels);
                Assert.Equal(expected[i], result.Measurement);
            }
            Assert.Null(WpfTestHost.Invoke(() => measurementBuffer.GetValue(opener)));
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

            FillFixture(pixels, channels, changed: true);
            WriteFixture();
            File.SetLastWriteTimeUtc(path, revision.LastWriteTimeUtc.AddMinutes(-5));
            Assert.Equal(revision.Length, new FileInfo(path).Length);
            Assert.Null(await ProbeAsync(points[1]).WaitAsync(timeout));
            Assert.Null(WpfTestHost.Invoke(() => measurementBuffer.GetValue(opener)));

            await OpenAsync(clear: true).WaitAsync(timeout);
            var updated = Assert.IsType<CvcieProbeResult>(await ProbeAsync(points[1]).WaitAsync(timeout));
            Assert.NotEqual(expected[1], updated.Measurement);
            Assert.Equal(PoiMeasurementService.Calculate(reference, points[1]), updated.Measurement);
        }
        finally
        {
            try
            {
                Task retirement = WpfTestHost.Invoke(() =>
                {
                    view?.Dispose();
                    return view?.PendingContentRelease ?? Task.CompletedTask;
                });
                await retirement.WaitAsync(timeout);
            }
            finally { File.Delete(path); }
        }

        Task OpenAsync(bool clear) => WpfTestHost.Invoke(() =>
        {
            if (view == null)
            {
                EnsureImageViewTestResources();
                view = new ImageView();
                opener = new CVRawOpen(view.EditorContext);
                view.IEditorToolFactory.IImageOpens[".cvcie"] = opener;
            }
            if (clear) view.Clear();
            view.OpenImage(path);
            return view.ImageOpenCompletion;
        });

        Task<CvcieProbeResult?> ProbeAsync(PoiMeasurementPoint point)
            => WpfTestHost.Invoke(() => opener!.CalculateProbeAsync(point, CancellationToken.None).AsTask());

        void WriteFixture()
        {
            using CVCIEFile file = new()
            {
                Version = version, FileExtType = CVType.CIE, Rows = height, Cols = width,
                Bpp = 32, Channels = channels, Exp = Enumerable.Repeat(1f, channels).ToArray(), Data = pixels,
            };
            Assert.True(CVFileUtil.WriteCIEFile(path, file));
        }

        static void FillFixture(byte[] data, int channels, bool changed)
        {
            Span<float> samples = MemoryMarshal.Cast<byte, float>(data.AsSpan());
            for (int channel = 0; channel < channels; channel++)
            {
                int plane = channel * width * height;
                for (int pixel = 0; pixel < width * height; pixel++)
                    samples[plane + pixel] = ((pixel * (channel + 3) + channel * 37) % 163) - 41.25f + (changed ? 175 : 0);
                samples[plane + 10 * width + 17] += 1234.5f;
            }
        }
    }

    [Theory]
    [InlineData("continue")]
    [InlineData("reset")]
    [InlineData("replace")]
    public async Task CvcieProbeCoalescesSamplesAndKeepsItsSlotUntilTheWorkerReturns(string transition)
    {
        var first = new ImagePixelSample { PixelX = 2, PixelY = 3 };
        var skipped = new ImagePixelSample { PixelX = 5, PixelY = 4 };
        var latest = new ImagePixelSample { PixelX = 8, PixelY = 6 };
        PoiMeasurementPoint firstPoint = new(2, 3, 7, 7, PoiMeasurementShape.Circle);
        PoiMeasurementPoint latestPoint = new(8, 6, 9, 5, PoiMeasurementShape.Ellipse);
        CvcieProbeResult firstResult = new(3, new(1, 2, 3, 4, 5, 6, 7, 8, 9));
        CvcieProbeResult latestResult = new(1, new(0, 11, 0, 0, 0, 0, 0, 0, 0));
        var firstWorker = new TaskCompletionSource<CvcieProbeResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latestRendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<(PoiMeasurementPoint Point, CancellationToken Token)>();
        var rendered = new List<(ImagePixelSample Sample, PoiMeasurementPoint Point, CvcieProbeResult Result)>();
        ImageView? view = null;
        CvcieProbeUpdates? updates = null;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                view = new ImageView();
                updates = new CvcieProbeUpdates(view, (point, token) =>
                {
                    started.Add((point, token));
                    return point == firstPoint ? new(firstWorker.Task) : new(latestResult);
                }, (sample, point, result) =>
                {
                    rendered.Add((sample, point, result));
                    if (ReferenceEquals(sample, latest)) latestRendered.TrySetResult();
                });
                var options = CvcieMouseProbeOptions.GetOrCreate(view);
                options.MagnigifierType = MagnigifierType.Circle;
                options.Radius = 3.5;
                updates.OnPixelSampleChanged(null, first);
                updates.OnPixelSampleChanged(null, skipped);
                if (transition == "reset") updates.Reset();
                if (transition == "replace")
                {
                    long version = view.ContentVersion;
                    view.Clear();
                    Assert.NotEqual(version, view.ContentVersion);
                }
                options.MagnigifierType = MagnigifierType.Ellipse;
                options.RectWidth = 9;
                options.RectHeight = 5;
                updates.OnPixelSampleChanged(null, latest);
                options.RectWidth = 12; // A queued sample keeps the geometry at the time of the event.
                var active = Assert.Single(started);
                Assert.Equal(firstPoint, active.Point);
                if (transition == "reset") Assert.True(active.Token.IsCancellationRequested);
                Assert.Empty(rendered);
            });

            // This fake deliberately ignores cancellation, like an already-running synchronous native call.
            firstWorker.SetResult(firstResult);
            await latestRendered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(new[] { firstPoint, latestPoint }, started.Select(request => request.Point));
                Assert.Equal((latest, latestPoint, latestResult), rendered[^1]);
                if (transition == "continue")
                {
                    if (rendered.Count == 2) Assert.Equal((first, firstPoint, firstResult), rendered[0]);
                    else Assert.Single(rendered);
                }
                else Assert.Single(rendered);
            });
        }
        finally
        {
            WpfTestHost.Invoke(() =>
            {
                updates?.Reset();
                firstWorker.TrySetResult(null);
                view?.Dispose();
            });
        }
    }

    [Theory]
    [InlineData(".png", typeof(CommonImageOpen))]
    [InlineData(".tiff", typeof(Opentif))]
    public async Task OpenImage_SuccessRaisesOneCompletionWithFinalState(
        string extension,
        Type expectedOpenerType)
    {
        string filePath = Path.Combine(
            Path.GetTempPath(),
            $"{nameof(ImageOpenCompletionContractTests)}-{Guid.NewGuid():N}{extension}");
        ImageView? imageView = null;
        EventHandler<ImageViewImageSourceLoadedEventArgs>? loadedHandler = null;
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int completionCount = 0;
        Task openCompletion = Task.CompletedTask;

        try
        {
            WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                WriteEncodedImage(filePath);
                File.SetCreationTimeUtc(filePath, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(filePath, new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc));

                imageView = new ImageView();
                loadedHandler = (_, _) =>
                {
                    completionCount++;
                    completion.TrySetResult();
                };
                imageView.ImageSourceLoaded += loadedHandler;

                imageView.OpenImage(filePath);
                openCompletion = imageView.ImageOpenCompletion;
            });

            await openCompletion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(completion.Task.IsCompletedSuccessfully);

            var file = new FileInfo(filePath);
            var (length, created, modified) = (file.Length, file.CreationTime, file.LastWriteTime);
            OpenedImageState state = WpfTestHost.Invoke(() =>
            {
                Assert.Equal(length, imageView!.Config.GetProperties<long>(ImageViewPropertyKeys.FileSize));
                Assert.Equal(created, imageView.Config.GetProperties<DateTime>(ImageViewPropertyKeys.FileCreationTime));
                Assert.Equal(modified, imageView.Config.GetProperties<DateTime>(ImageViewPropertyKeys.FileModifiedTime));
                return CaptureState(imageView, completionCount);
            });

            Assert.Equal(1, state.CompletionCount);
            Assert.Equal(2, state.PixelWidth);
            Assert.Equal(3, state.PixelHeight);
            Assert.Equal(Path.GetFileName(filePath), state.FileName);
            Assert.Equal(filePath, state.FilePath);
            Assert.Equal(filePath, state.FileSource);
            Assert.Equal(2, state.MetadataWidth);
            Assert.Equal(3, state.MetadataHeight);
            Assert.Equal(expectedOpenerType, state.OpenerType);
        }
        finally
        {
            if (imageView != null)
            {
                WpfTestHost.Invoke(() =>
                {
                    if (loadedHandler != null)
                        imageView.ImageSourceLoaded -= loadedHandler;
                    imageView.Dispose();
                });
            }

            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".tiff")]
    public async Task OpenImage_WhenPathChangesBeforeDecodeCompletes_DiscardsStaleFrame(string extension)
    {
        string filePath = Path.Combine(
            Path.GetTempPath(),
            $"{nameof(ImageOpenCompletionContractTests)}-{Guid.NewGuid():N}{extension}");
        string missingFilePath = Path.Combine(
            Path.GetTempPath(),
            $"{nameof(ImageOpenCompletionContractTests)}-missing-{Guid.NewGuid():N}{extension}");
        ImageView? imageView = null;
        int completionCount = 0;
        Task firstCompletion = Task.CompletedTask;

        try
        {
            WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                WriteEncodedImage(filePath);

                imageView = new ImageView();
                imageView.ImageSourceLoaded += (_, _) => completionCount++;

                imageView.OpenImage(filePath);
                firstCompletion = imageView.ImageOpenCompletion;
                imageView.OpenImage(missingFilePath);
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstCompletion.WaitAsync(TimeSpan.FromSeconds(10)));

            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(missingFilePath, imageView!.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath));
                Assert.Null(imageView.ViewBitmapSource);
                Assert.Equal(0, completionCount);
            });
        }
        finally
        {
            if (imageView != null)
                WpfTestHost.Invoke(imageView.Dispose);

            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Theory]
    [InlineData(".png")]
    public async Task ClearWhileContentProviderIsPreparingDisposesLateCapability(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"colorvision-late-content-{Guid.NewGuid():N}{extension}");
        ImageView? view = null;
        DelayedContentProvider provider = new();
        Task completion = Task.CompletedTask;
        int loadedCount = 0;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                WriteEncodedImage(path);
                view = new ImageView { EnableEditorImageServices = false };
                view.RegisterImageContentProvider(provider);
                view.ImageSourceLoaded += (_, _) => loadedCount++;
                view.OpenImage(path);
                completion = view.ImageOpenCompletion;
            });
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(() => view!.Clear());
            provider.Continue.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(TimeSpan.FromSeconds(10)));
            WpfTestHost.Invoke(() =>
            {
                Assert.Null(view!.ViewBitmapSource);
                Assert.Null(view.ImageContent);
                Assert.Null(view.ImageContentCapability);
                Assert.Equal(0, loadedCount);
                Assert.True(provider.Capability.Disposed);
                Assert.False(provider.Capability.Activated);
            });
        }
        finally
        {
            provider.Continue.TrySetResult();
            if (view != null) WpfTestHost.Invoke(view.Dispose);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private sealed class DelayedContentProvider(string? delayedPath = null) : IImageContentProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DelayedCapability Capability { get; } = new();
        public DelayedCapability ImmediateCapability { get; } = new();
        public async Task<IImageContentCapability?> PrepareAsync(EditorContext context, DecodedImageContent content, CancellationToken cancellationToken)
        {
            if (delayedPath != null && !string.Equals(delayedPath, content.FilePath, StringComparison.Ordinal)) return ImmediateCapability;
            Started.TrySetResult();
            // Deliberately return despite cancellation, as a third-party provider might.
            await Continue.Task;
            return Capability;
        }
    }

    private sealed class DelayedCapability : IImageContentCapability
    {
        public bool Activated { get; private set; }
        public bool Disposed { get; private set; }
        public void Activate() => Activated = true;
        public void Dispose() => Disposed = true;
        public IEnumerable<IEditorTool> GetEditorTools() => [];
        public void OnEditorToolsActivated(EditorContext context) { }
        public void OnEditorToolsDeactivated(EditorContext context) { }
    }

    private static OpenedImageState CaptureState(ImageView imageView, int completionCount)
    {
        BitmapSource source = Assert.IsAssignableFrom<BitmapSource>(imageView.ViewBitmapSource);
        return new OpenedImageState(
            completionCount,
            source.PixelWidth,
            source.PixelHeight,
            imageView.Config.GetProperties<string>(ImageViewPropertyKeys.FileName),
            imageView.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath),
            imageView.Config.GetProperties<string>(ImageViewPropertyKeys.FileSource),
            imageView.Config.GetProperties<int>(ImageViewPropertyKeys.ImageWidth),
            imageView.Config.GetProperties<int>(ImageViewPropertyKeys.ImageHeight),
            imageView.EditorContext.IImageOpen?.GetType());
    }

    private static void WriteEncodedImage(string filePath, bool landscape = false)
    {
        byte[] pixels =
        [
            0x00, 0x00, 0xFF, 0xFF,
            0x00, 0xFF, 0x00, 0xFF,
            0xFF, 0x00, 0x00, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF,
            0x00, 0xFF, 0xFF, 0xFF,
            0xFF, 0x00, 0xFF, 0xFF,
        ];
        int width = landscape ? 3 : 2;
        int height = landscape ? 2 : 3;
        BitmapSource source = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            width * 4);
        BitmapEncoder encoder = Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".png" => new PngBitmapEncoder(),
            ".tiff" => new TiffBitmapEncoder(),
            _ => throw new InvalidOperationException($"Unsupported test image extension: {filePath}"),
        };
        encoder.Frames.Add(BitmapFrame.Create(source));

        using FileStream stream = new(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }

    private static void EnsureImageViewTestResources()
    {
        Application application = Application.Current ?? new Application();
        application.Resources["TextBox.Small"] = new Style(typeof(TextBox));
        application.Resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        application.Resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        application.Resources["ToolBarImage"] = new Style(typeof(Image));
        application.Resources["BaseStyle"] = new Style(typeof(Control));
        application.Resources["InputElementBaseStyle"] ??= new Style(typeof(Control));
        application.Resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        application.Resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
    }

    private sealed record OpenedImageState(
        int CompletionCount,
        int PixelWidth,
        int PixelHeight,
        string? FileName,
        string? FilePath,
        string? FileSource,
        int MetadataWidth,
        int MetadataHeight,
        Type? OpenerType);
}
