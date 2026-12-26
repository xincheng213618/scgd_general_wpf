using ColorVision.Core;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Tif;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Layers;
using ColorVision.Engine.Impl.SolutionImpl;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.POI;
using ColorVision.ImageEditor.Draw.Special;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImageOpenCompletionContractTests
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task StandaloneRawAdoptsTheDisplayedRevisionEvenIfTheFileChangesBeforeEditorStartup(bool calibrated)
    {
        int width = calibrated ? 9 : 2049, height = calibrated ? 7 : 1370;
        string path = Path.Combine(Path.GetTempPath(), $"viewer-{Guid.NewGuid():N}.cvraw");
        bool cached = CVFileReadCache.IsEnabled;
        IConfigService previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler());
            CVFileReadCache.IsEnabled = false;
            using var raw = RawColorCalibrationTests.CreateRaw(width, height, 8, 3);
            raw.Data[0] = 75;
            Assert.True(CVFileUtil.WriteCIEFile(path, raw));
            if (calibrated)
            {
                var transform = RawColorTransformV1.Create();
                transform.InterleavedBgr = 1;
                var snapshot = ColorCalibrationSnapshot.Create(transform, width, height, 8, raw.Exp, "viewer");
                CameraFileTestData.WriteCalibration(path, snapshot, canReplay: true);
            }
            long originalLength = new FileInfo(path).Length;
            await WpfTestHost.Invoke(async () =>
            {
                EnsureImageViewTestResources();
                CvcieDisplayConfig.Current.EnableTrueColor = false;
                using var first = await CVRawOpen.PrepareFirstRawAsync(path, CancellationToken.None);
                Assert.NotNull(first);
                raw.Data[0] = 140;
                File.Delete(path);
                Assert.True(CVFileUtil.WriteCIEFile(path, raw));
                using ImageView view = ImageView.CreateForFile(path, first.Attach);
                PoiImageViewComponent.SetIsTemplateSelectorEnabled(view, false);
                await view.ImageOpenCompletion;
                Assert.Same(first.Display, view.ViewBitmapSource);
                Assert.Equal(originalLength, view.Config.GetProperties<long>(ImageViewPropertyKeys.FileSize));
                Assert.Equal(calibrated, view.Config.GetProperties<bool>("HasCieMeasurements"));
                using var original = view.AcquireImageFrame();
                Assert.Equal(75, Marshal.ReadByte(original!.Image.pData));

                Assert.True(view.RestoreOriginalImage());
                await view.ImageOpenCompletion;
                Assert.False(view.Config.GetProperties<bool>("HasCieMeasurements"));
                using var replacement = view.AcquireImageFrame();
                Assert.Equal(140, Marshal.ReadByte(replacement!.Image.pData));
                Assert.Equal(75, Marshal.ReadByte(original.Image.pData));
            }).WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            File.Delete(path);
            CVFileReadCache.IsEnabled = cached;
            TestEnvironment.SetConfig(previous);
        }
    }

    [Theory]
    [InlineData(".cvraw")]
    [InlineData(".cvcie")]
    public async Task StandaloneViewerRecoversFromFailedFirstOpenWithWorkingTools(string extension)
    {
        string missing = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}{extension}");
        string replacement = Path.ChangeExtension(missing, ".png");
        try
        {
            await WpfTestHost.Invoke(async () =>
            {
                EnsureImageViewTestResources();
                WriteEncodedImage(replacement);
                using ImageView view = ImageView.CreateForFile(missing);
                PoiImageViewComponent.SetIsTemplateSelectorEnabled(view, false);
                // Components can enumerate the public collection before the first decode or tool query.
                var workbench = Assert.Single(view.IEditorToolFactory.IEditorTools, tool => tool.GuidId == "AnalysisWorkbench");
                await Assert.ThrowsAsync<FileNotFoundException>(() => view.ImageOpenCompletion);
                Assert.Same(workbench, view.IEditorToolFactory.GetIEditorTool("AnalysisWorkbench"));

                Assert.True(view.TryOpenImage(replacement));
                await view.ImageOpenCompletion;
                Assert.Equal(replacement, view.Config.FilePath);
                Assert.Equal(2, Assert.IsType<WriteableBitmap>(view.ViewBitmapSource).PixelWidth);
                Assert.Same(workbench, Assert.Single(view.IEditorToolFactory.IEditorTools, tool => tool.GuidId == "AnalysisWorkbench"));
            }).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { File.Delete(replacement); }
    }

    [Fact]
    public Task StandaloneViewerDoesNotAttributeAReplacementFailureToTheFirstFile() => WpfTestHost.Invoke(async () =>
    {
        EnsureImageViewTestResources();
        string path = Path.Combine(Path.GetTempPath(), $"viewer-{Guid.NewGuid():N}.cvcie");
        string missing = Path.ChangeExtension(path, ".missing.cvcie");
        var resources = new ResourceDictionary();
        resources[typeof(Window)] = new Style(typeof(Window))
        {
            Setters = { new Setter(Window.ShowActivatedProperty, false), new Setter(Window.ShowInTaskbarProperty, false), new Setter(UIElement.OpacityProperty, 0d) }
        };
        var content = DependencyPropertyDescriptor.FromProperty(Window.ContentProperty, typeof(Window));
        Window? window = null;
        try
        {
            WriteCvcieMeasurementFixture(path, 1);
            Application.Current.Resources.MergedDictionaries.Add(resources);
            await CVRawStandaloneFileProcessor.OpenAtStartupAsync(path, () =>
            {
                window = Application.Current.Windows.OfType<Window>().Single(w => w.Title == path);
                content.AddValueChanged(window, ReplaceOnAttachment);
                return Task.CompletedTask;
            }, () => { });

            var view = Assert.IsType<ImageView>(window!.Content);
            await Assert.ThrowsAsync<FileNotFoundException>(() => view.ImageOpenCompletion);
            Assert.Equal(missing, window.Title);
        }
        finally
        {
            if (window != null) content.RemoveValueChanged(window, ReplaceOnAttachment);
            window?.Close();
            Application.Current.Resources.MergedDictionaries.Remove(resources);
            File.Delete(path);
        }

        void ReplaceOnAttachment(object? sender, EventArgs args)
        {
            if (window?.Content is not ImageView editor) return;
            PoiImageViewComponent.SetIsTemplateSelectorEnabled(editor, false);
            window.Title = missing;
            Assert.True(editor.TryOpenImage(missing));
        }
    }).WaitAsync(TimeSpan.FromSeconds(10));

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
                Assert.Equal("RAW", view.SelectedLayer?.DisplayName);
                Assert.Equal(Visibility.Collapsed, view.ComboBoxLayers.Visibility);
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
        bool originalTrueColor = WpfTestHost.Invoke(() => CvcieDisplayConfig.Current.EnableTrueColor);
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
                CvcieDisplayConfig.Current.EnableTrueColor = false;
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
                Assert.Equal("CIE", Assert.IsType<ImageLayerDescriptor>(view.ComboBoxLayers.Items[0]).DisplayName);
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
                    CvcieDisplayConfig.Current.EnableTrueColor = originalTrueColor;
                    return view?.PendingContentRelease ?? Task.CompletedTask;
                });
                await retirement.WaitAsync(timeout);
            }
            finally { File.Delete(path); }
        }

        static byte GrayValue(int x, int y) => (byte)((x * 7 + y * 13) % 256);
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
                var options = view.Preferences.Profile<CvcieMouseProbeOptions>();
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
    [InlineData(".png", typeof(CommonImageOpen), "PNG")]
    [InlineData(".BMP", typeof(CommonImageOpen), "BMP")]
    [InlineData(".jpg", typeof(CommonImageOpen), "JPG")]
    [InlineData(".JPEG", typeof(CommonImageOpen), "JPG")]
    [InlineData(".gif", typeof(CommonImageOpen), "GIF")]
    [InlineData(".tif", typeof(Opentif), "TIF")]
    [InlineData(".tiff", typeof(Opentif), "TIF")]
    public async Task OpenImage_SuccessRaisesOneCompletionWithFinalState(
        string extension,
        Type expectedOpenerType,
        string expectedFormat)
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
                Assert.Equal(expectedFormat, imageView.SelectedLayer?.DisplayName);
                Assert.Equal(Visibility.Visible, imageView.ComboBoxLayers.Visibility);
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
            ".bmp" => new BmpBitmapEncoder(),
            ".jpg" or ".jpeg" => new JpegBitmapEncoder(),
            ".gif" => new GifBitmapEncoder(),
            ".tif" or ".tiff" => new TiffBitmapEncoder(),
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
