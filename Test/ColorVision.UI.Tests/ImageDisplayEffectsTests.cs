using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Documents;
using ColorVision.ImageEditor.Presentation;
using ColorVision.ImageEditor.Presentation.PseudoColor;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class ImageDisplayEffectsTests
{
    [Theory]
    [InlineData(true, 5, 3)]
    [InlineData(false, 9, 3)]
    [InlineData(true, 1783, 1181)]
    [InlineData(false, 1153, 913)]
    public async Task PackedColorRenderProxyPreservesChannelsAcrossRows(bool rgb, int width, int height)
    {
        int inputStride = width * 3 + 2;
        byte[] input = new byte[inputStride * height];
        new Random(632).NextBytes(input);
        WriteableBitmap source = WpfTestHost.Invoke(() =>
        {
            WriteableBitmap bitmap = new(width, height, 110, 120, rgb ? PixelFormats.Rgb24 : PixelFormats.Bgr24, null);
            bitmap.WritePixels(new Int32Rect(0, 0, width, height), input, inputStride, 0);
            bitmap.Freeze();
            return bitmap;
        });

        var proxy = Assert.IsAssignableFrom<BitmapSource>(await Task.Run(() => ImageRenderProxy.TryCreate(source)));

        Assert.True(proxy.IsFrozen);
        Assert.Equal(PixelFormats.Bgr32, proxy.Format);
        Assert.Equal((width, height, source.DpiX, source.DpiY), (proxy.PixelWidth, proxy.PixelHeight, proxy.DpiX, proxy.DpiY));
        int outputStride = width * 4;
        byte[] expected = new byte[outputStride * height];
        byte[] actual = new byte[expected.Length];
        proxy.CopyPixels(actual, outputStride, 0);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int from = y * inputStride + x * 3;
                int to = y * outputStride + x * 4;
                expected[to] = input[from + (rgb ? 2 : 0)];
                expected[to + 1] = input[from + 1];
                expected[to + 2] = input[from + (rgb ? 0 : 2)];
                expected[to + 3] = 255;
            }
        }
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task LargeRgb48RenderProxyKeepsPixelsAfterClosingTheSectionHandle()
    {
        const int width = 4097, height = 4096;
        int[] rows = [0, height / 2, height - 1];
        byte[][] input = new byte[rows.Length][];
        WriteableBitmap source = WpfTestHost.Invoke(() =>
        {
            WriteableBitmap bitmap = new(width, height, 96, 96, PixelFormats.Rgb48, null);
            for (int i = 0; i < rows.Length; i++)
            {
                byte[] packed = new byte[width * 6];
                new Random(269 + i).NextBytes(packed);
                input[i] = packed;
                bitmap.WritePixels(new Int32Rect(0, rows[i], width, 1), packed, packed.Length, 0);
            }
            bitmap.Freeze();
            return bitmap;
        });

        var proxy = Assert.IsType<InteropBitmap>(await Task.Run(() => ImageRenderProxy.TryCreate(source)));
        Assert.True(proxy.IsFrozen);
        Assert.Equal(PixelFormats.Bgr32, proxy.Format);
        Assert.Equal((width, height, 96d, 96d), (proxy.PixelWidth, proxy.PixelHeight, proxy.DpiX, proxy.DpiY));

        byte[] pixels = new byte[width * 4];
        for (int i = 0; i < rows.Length; i++)
        {
            byte[] expected = new byte[pixels.Length];
            byte[] packed = input[i];
            for (int x = 0; x < width; x++)
            {
                expected[4 * x] = packed[6 * x + 5];
                expected[4 * x + 1] = packed[6 * x + 3];
                expected[4 * x + 2] = packed[6 * x + 1];
                expected[4 * x + 3] = 255;
            }
            proxy.CopyPixels(new Int32Rect(0, rows[i], width, 1), pixels, pixels.Length, 0);
            Assert.Equal(expected, pixels);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void LargePaddedBgr48ChannelPreviewKeepsEverySelectedSample(int channel)
    {
        const int width = 2071, height = 1037;
        const int rowWords = width * 3 + 5;
        ushort[] source = new ushort[rowWords * height];
        ushort[] expected = new ushort[width * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = y * rowWords + x * 3;
            source[offset] = (ushort)(y * 17 + x * 61);
            source[offset + 1] = (ushort)(y * 229 + x * 43);
            source[offset + 2] = (ushort)(y * 5 + x * 137);
            expected[y * width + x] = source[offset + channel];
        }

        GCHandle pin = GCHandle.Alloc(source, GCHandleType.Pinned);
        try
        {
            HImage input = new()
            {
                cols = width, rows = height, depth = 16, channels = 3,
                stride = rowWords * sizeof(ushort), pData = pin.AddrOfPinnedObject(), isDispose = true,
            };
            WriteableBitmap display = WpfTestHost.Invoke(() => ImageChannelPresenter.PrepareChannel(input, channel));
            ushort[] actual = new ushort[expected.Length];
            display.CopyPixels(actual, width * sizeof(ushort), 0);

            Assert.True(display.IsFrozen);
            Assert.Equal(PixelFormats.Gray16, display.Format);
            Assert.Equal(expected, actual);
        }
        finally { pin.Free(); }
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(1)]
    public void LargeBgr48ChannelPreviewRejectsInvalidSourceStrides(int strideOffset)
    {
        const int width = 2071, height = 1037;
        const int rowBytes = width * 6;
        IntPtr pixels = Marshal.AllocCoTaskMem((rowBytes + 2) * height);
        try
        {
            HImage input = new()
            {
                cols = width, rows = height, depth = 16, channels = 3,
                stride = rowBytes + strideOffset, pData = pixels, isDispose = true,
            };
            WpfTestHost.Invoke(() =>
                Assert.Throws<OpenCvSharp.OpenCVException>(() => ImageChannelPresenter.PrepareChannel(input, 0)));
        }
        finally { Marshal.FreeCoTaskMem(pixels); }
    }

    [Fact]
    public void ChannelSelectionReturnsItsFrameWhenAcquisitionSelectsANewerDisplay()
    {
        WpfTestHost.Invoke(() =>
        {
            using ImageFrameStore store = new();
            store.Invalidate();
            using EffectsFixture fixture = new() { SelectedChannel = 2 };
            using ImageChannelPresenter presenter = new(fixture.Context);
            byte[] sourcePixels = [11, 21, 31, 41, 51, 61, 71, 81, 91, 101, 111, 121];
            WriteableBitmap source = new(2, 2, 96, 96, PixelFormats.Bgr24, null);
            source.WritePixels(new Int32Rect(0, 0, 2, 2), sourcePixels, 6, 0);
            source.Freeze();
            WriteableBitmap replacement = new(2, 2, 96, 96, PixelFormats.Gray8, null);
            replacement.WritePixels(new Int32Rect(0, 0, 2, 2), new byte[] { 201, 202, 203, 204 }, 2, 0);
            replacement.Freeze();
            fixture.Source = source;
            fixture.Context.Presentation.Publish(source, null);
            Guid documentId = fixture.Context.DocumentInstanceId;
            long revision = fixture.Context.ImageRevision;
            ImageFrameLease? borrowed = null;
            int releases = 0;
            fixture.AcquireFrame = () =>
            {
                borrowed = store.AcquireOrCreate(() =>
                {
                    IntPtr pixels = Marshal.AllocCoTaskMem(sourcePixels.Length);
                    Marshal.Copy(sourcePixels, 0, pixels, sourcePixels.Length);
                    return new HImage { pData = pixels, rows = 2, cols = 2, channels = 3, depth = 8, stride = 6 };
                }, image => { image.Dispose(); releases++; });
                store.Dispose();
                fixture.Context.Presentation.Publish(replacement, replacement);
                return borrowed;
            };

            presenter.SelectChannel(2);

            Assert.Equal(1, fixture.AcquireCount);
            Assert.Equal(1, releases);
            ImageFrameLease returned = Assert.IsType<ImageFrameLease>(borrowed);
            Assert.Throws<ObjectDisposedException>(() => { _ = returned.Image; });
            Assert.Same(replacement, fixture.Context.Presentation.DisplaySource);
            Assert.Same(replacement, fixture.Context.FunctionImage);
            Assert.Same(source, fixture.Source);
            Assert.Equal(documentId, fixture.Context.DocumentInstanceId);
            Assert.Equal(revision, fixture.Context.ImageRevision);
            byte[] actualSource = new byte[12];
            source.CopyPixels(actualSource, 6, 0);
            Assert.Equal(sourcePixels, actualSource);
        });
    }

    [Fact]
    public async Task DisablingPseudoColorCannotOverwriteADisplaySelectedAfterChannelCapture()
    {
        TimeSpan watchdog = TimeSpan.FromSeconds(10);
        using ImageFrameStore store = new();
        store.Invalidate();
        TaskCompletionSource<ImageFrameLease> capturedFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? replacementPublication = null;
        int releaseCount = 0;
        byte[] sourcePixels = [11, 21, 31, 41, 51, 61, 71, 81, 91, 101, 111, 121];
        WriteableBitmap? source = null;
        WriteableBitmap? replacement = null;
        Guid documentId = Guid.Empty;
        long revision = 0;
        EffectsFixture fixture = WpfTestHost.Invoke(() =>
        {
            EffectsFixture result = new() { SelectedChannel = 2 };
            source = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Bgr24, null);
            source.WritePixels(new Int32Rect(0, 0, 2, 2), sourcePixels, 6, 0);
            source.Freeze();
            replacement = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray8, null);
            replacement.WritePixels(new Int32Rect(0, 0, 2, 2), new byte[] { 201, 202, 203, 204 }, 2, 0);
            replacement.Freeze();
            result.Source = source;
            result.Context.Presentation.Publish(source, null);
            documentId = result.Context.DocumentInstanceId;
            revision = result.Context.ImageRevision;
            result.State.IsAutoSetRange = false;
            result.AcquireFrame = () =>
            {
                ImageFrameLease lease = Assert.IsType<ImageFrameLease>(store.AcquireOrCreate(() =>
                {
                    IntPtr pixels = Marshal.AllocCoTaskMem(sourcePixels.Length);
                    Marshal.Copy(sourcePixels, 0, pixels, sourcePixels.Length);
                    return new HImage { pData = pixels, rows = 2, cols = 2, channels = 3, depth = 8, stride = 6 };
                }, image =>
                {
                    image.Dispose();
                    Interlocked.Increment(ref releaseCount);
                    released.TrySetResult(true);
                }));
                // Queue a real newer selection without pumping inside capture. Send precedes the prepared frame's UI commit.
                replacementPublication = result.Context.Dispatcher.InvokeAsync(
                    () => result.Context.Presentation.Publish(replacement, replacement), DispatcherPriority.Send).Task;
                capturedFrame.TrySetResult(lease);
                return lease;
            };
            return result;
        });
        try
        {
            WpfTestHost.Invoke(() =>
            {
                fixture.State.IsEnabled = true;
                fixture.Context.DisplayEffects.Invalidate();
                fixture.State.IsEnabled = false;
            });
            ImageFrameLease lease = await capturedFrame.Task.WaitAsync(watchdog);
            Task publication = WpfTestHost.Invoke(() => Assert.IsAssignableFrom<Task>(replacementPublication));
            await publication.WaitAsync(watchdog);
            // Retire the store's reference: its release callback now deterministically waits for the controller's lease return.
            store.Dispose();
            await released.Task.WaitAsync(watchdog);
            Assert.Throws<ObjectDisposedException>(() => { _ = lease.Image; });
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(1, fixture.AcquireCount);
                Assert.Equal(1, Volatile.Read(ref releaseCount));
                Assert.False(fixture.State.IsEnabled);
                Assert.Same(replacement, fixture.Context.Presentation.DisplaySource);
                Assert.Same(replacement, fixture.Context.FunctionImage);
                Assert.Same(source, fixture.Source);
                Assert.Equal(documentId, fixture.Context.DocumentInstanceId);
                Assert.Equal(revision, fixture.Context.ImageRevision);
                byte[] actualSource = new byte[12];
                source!.CopyPixels(actualSource, 6, 0);
                Assert.Equal(sourcePixels, actualSource);
            });
        }
        finally { WpfTestHost.Invoke(fixture.Dispose); }
    }

    private sealed class EffectsFixture : IDisposable
    {
        private readonly ImageDocument _document = new(Dispatcher.CurrentDispatcher);
        internal ImageSource? Source
        {
            get => _document.Source;
            set => _document.AssignSource(value);
        }
        internal int SelectedChannel { get; set; }
        internal bool OwnerDisposed { get; set; }
        internal int AcquireCount { get; private set; }
        internal Func<ImageFrameLease?>? AcquireFrame { get; set; }
        internal ImageProcessingContext Context { get; }
        internal DrawCanvas Canvas { get; } = new();
        internal PseudoColorState State => Context.DisplayEffects.PseudoColor;

        internal EffectsFixture()
        {
            _document.Invalidate(ImageDocumentMutationKind.SourcePixelsChanged);
            Context = new ImageProcessingContext(new ImageViewConfig(), Canvas, Dispatcher.CurrentDispatcher,
                new ImageProcessingContextBinding
                {
                    IsInitialized = static () => false,
                    GetDocumentInstanceId = () => _document.Id,
                    IsDisposed = () => OwnerDisposed,
                    GetImageRevision = () => _document.Revision,
                    AcquireImageFrame = () =>
                    {
                        AcquireCount++;
                        return AcquireFrame?.Invoke();
                    },
                    IsCurrentImageRevision = revision => !OwnerDisposed && _document.IsCurrent(revision),
                    NotifySourcePixelsChanged = () => { },
                    CommitSourcePixels = value =>
                    {
                        Source = value;
                        _document.Invalidate(ImageDocumentMutationKind.SourcePixelsChanged);
                    },
                    GetViewBitmapSource = () => Source,
                    SetViewBitmapSource = value => Source = value,
                    GetSelectedLayerSourceChannelIndex = () => SelectedChannel,
                    SetImageSource = value => Source = value,
                    UpdateZoomAndScale = () => { },
                }, ImageAlgorithmPlatform.Runtime, new ImagePresentation(_document, Canvas));
        }

        public void Dispose()
        {
            OwnerDisposed = true;
            Context.StreamPresentation.Dispose();
            Context.DisplayEffects.Dispose();
            Context.DisposeAlgorithmOverlays();
            _document.Dispose();
        }
    }
}
