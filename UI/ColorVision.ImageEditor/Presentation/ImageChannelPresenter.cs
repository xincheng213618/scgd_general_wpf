using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using log4net;
using OpenCvSharp;
using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Presentation;

internal enum ChannelSelectionResult
{
    Superseded,
    Ordinary,
    StreamAccepted,
    StreamRejected,
    StaticPseudoHandled,
}

/// <summary>Produces channel previews without owning the document or the display surface.</summary>
internal sealed class ImageChannelPresenter(ImageProcessingContext context) : IDisposable
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ImageChannelPresenter));
    private readonly object _selectionSync = new();
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private CancellationTokenSource? _selection;
    private bool _disposed;

    private sealed class ChannelTarget
    {
        public ChannelTarget(WriteableBitmap bitmap, IntPtr buffer, int stride, MatType type)
        {
            Bitmap = bitmap;
            Buffer = buffer;
            Stride = stride;
            Type = type;
        }

        public WriteableBitmap Bitmap { get; }
        public IntPtr Buffer { get; }
        public int Stride { get; }
        public MatType Type { get; }
        public bool IsLocked { get; private set; } = true;

        public void Unlock(bool hasPixels)
        {
            if (!IsLocked) return;
            try
            {
                if (hasPixels) Bitmap.AddDirtyRect(new Int32Rect(0, 0, Bitmap.PixelWidth, Bitmap.PixelHeight));
            }
            finally
            {
                Bitmap.Unlock();
                IsLocked = false;
            }
        }
    }

    public ChannelSelectionResult SelectChannel(int channel, bool preferStream = false,
        (BitmapSource Pixels, ImageSource Source, long Revision)? frozenSource = null)
    {
        context.Dispatcher.VerifyAccess();
        if (_disposed || context.IsDisposed || context.ViewBitmapSource == null) return ChannelSelectionResult.Superseded;
        CancellationTokenSource selection = BeginSelection();
        ImageFrameLease? lease = null;
        bool handedOff = false;
        try
        {
            if (preferStream && context.DisplayEffects.TryRefreshOwnedStaticSelection(channel))
                return ChannelSelectionResult.StaticPseudoHandled;

            Guid documentId = context.DocumentInstanceId;
            long revision = context.ImageRevision;
            ImageSource source = context.ViewBitmapSource;
            long claimSequence = context.AlgorithmClaimSequence;
            long selectionVersion = context.Presentation.SelectionVersion;
            bool restoredPreview = context.SupersedePreviewForDisplaySelection();
            long expectedSelectionVersion = selectionVersion + (restoredPreview ? 1 : 0);

            bool CanContinue() => !_disposed && !context.IsDisposed && !selection.IsCancellationRequested
                && context.DocumentInstanceId == documentId && context.IsCurrentImageRevision(revision)
                && ReferenceEquals(context.ViewBitmapSource, source) && context.AlgorithmClaimSequence == claimSequence
                && !context.HasActiveAlgorithmPreview && context.Presentation.SelectionVersion == expectedSelectionVersion;

            // Cancel publishes the canonical source synchronously. Its subscribers may
            // already have selected another display, source, channel, or algorithm owner.
            if (!CanContinue()) return ChannelSelectionResult.Superseded;
            if (channel == -1)
            {
                context.Presentation.RestoreSource();
                expectedSelectionVersion++;
                return CanContinue() ? ChannelSelectionResult.Ordinary : ChannelSelectionResult.Superseded;
            }

            ChannelSelectionResult result = ChannelSelectionResult.Ordinary;
            ImagePresentationRequest? request = null;
            if (preferStream && channel is >= 0 and < 3 && channel == context.GetSelectedLayerSourceChannelIndex()
                && (!context.DisplayEffects.PseudoColor.IsEnabled || !context.DisplayEffects.PseudoColor.IsAutoSetRange)
                && context.StreamPresentation.IsActive
                && source is BitmapSource bitmap && (bitmap.Format == PixelFormats.Bgr24 || bitmap.Format == PixelFormats.Bgr32
                    || bitmap.Format == PixelFormats.Bgra32 || bitmap.Format == PixelFormats.Pbgra32 || bitmap.Format == PixelFormats.Rgb24
                    || bitmap.Format == PixelFormats.Rgb48 || bitmap.Format == PixelFormats.Rgba64))
            {
                context.DisplayEffects.RetirePreviewForStreamSelection();
                if (!CanContinue()) return ChannelSelectionResult.Superseded;
                request = context.Presentation.BeginRequest();
                expectedSelectionVersion++;
                StreamRefreshResult refresh = context.StreamPresentation.TryRefreshCurrent(CanContinue);
                if (!CanContinue() || refresh == StreamRefreshResult.Superseded) return ChannelSelectionResult.Superseded;
                if (refresh == StreamRefreshResult.Accepted) return ChannelSelectionResult.StreamAccepted;
                // The stream predicate already declined this selection. Ordinary fallback
                // must not invoke the same effect refresh and predicate a second time.
                result = ChannelSelectionResult.StreamRejected;
            }

            BitmapSource? packed = null;
            if (frozenSource is { } frozen && ReferenceEquals(source, frozen.Source) && revision == frozen.Revision
                && !context.StreamPresentation.IsActive && channel is >= 0 and < 3 && CanReadFrozenRgb48(frozen.Pixels))
                packed = frozen.Pixels;
            if (packed == null) lease = context.AcquireImageFrame();
            if ((packed == null && lease == null) || !CanContinue()) return ChannelSelectionResult.Superseded;
            _ = RenderAsync(lease, packed, request ?? context.Presentation.BeginRequest(), channel, selection);
            lease = null;
            handedOff = true;
            return result;
        }
        finally
        {
            lease?.Dispose();
            if (!handedOff) CompleteSelection(selection);
        }
    }

    private CancellationTokenSource BeginSelection()
    {
        CancellationTokenSource selection = new();
        lock (_selectionSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _selection?.Cancel();
            _selection = selection;
        }
        return selection;
    }

    private void CompleteSelection(CancellationTokenSource selection)
    {
        lock (_selectionSync)
        {
            if (ReferenceEquals(_selection, selection)) _selection = null;
        }
        selection.Dispose();
    }

    internal void CancelPending()
    {
        lock (_selectionSync)
        {
            _selection?.Cancel();
        }
    }

    private async Task RenderAsync(ImageFrameLease? lease, BitmapSource? packed, ImagePresentationRequest request, int channel,
        CancellationTokenSource selection)
    {
        bool enteredGate = false;
        try
        {
            await _renderGate.WaitAsync(selection.Token).ConfigureAwait(false);
            enteredGate = true;
            selection.Token.ThrowIfCancellationRequested();

            WriteableBitmap prepared = await Task.Run(() => packed == null
                ? PrepareChannel(lease!.Image, channel)
                : PrepareFrozenRgb48Channel(packed, channel, selection.Token), selection.Token).ConfigureAwait(false);

            await context.Dispatcher.InvokeAsync(() =>
            {
                if (context.IsDisposed || selection.IsCancellationRequested || !context.Presentation.IsCurrent(request)) return;
                context.Presentation.TryPublish(request, prepared, prepared);
            });
        }
        catch (OperationCanceledException) when (selection.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("Unable to render the selected image channel.", ex);
        }
        finally
        {
            lease?.Dispose();
            if (enteredGate) _renderGate.Release();
            CompleteSelection(selection);
        }
    }

    internal static WriteableBitmap PrepareChannel(HImage source, int channel)
    {
        if (channel < 0 || channel >= source.channels)
            throw new ArgumentOutOfRangeException(nameof(channel), channel, "Channel must identify a source channel.");
        ChannelTarget target = CreateTarget(source.cols, source.rows, source.depth);
        bool hasPixels = false;
        try
        {
            ExtractPixels(source, target, channel);
            hasPixels = true;
        }
        finally { target.Unlock(hasPixels); }
        target.Bitmap.Freeze();
        return target.Bitmap;
    }

    private static void ExtractPixels(HImage source, ChannelTarget target, int channel)
    {
        if (Ssse3.IsSupported && Environment.ProcessorCount > 1 && source.depth == 16 && source.channels == 3
            && source.rows >= 8 && (long)source.cols * source.rows >= 2 * 1024 * 1024
            && source.pData != IntPtr.Zero && (source.stride & 1) == 0 && source.stride >= (long)source.cols * 6)
        {
            ExtractBgr48(source, target, channel);
            return;
        }

        using Mat input = Mat.FromPixelData(source.rows, source.cols,
            MatType.MakeType(GetOpenCvDepth(source.depth), source.channels), source.pData, source.stride);
        using Mat output = Mat.FromPixelData(source.rows, source.cols, target.Type, target.Buffer, target.Stride);
        Cv2.ExtractChannel(input, output, channel);
    }

    private const int PackedStripeBytes = 512 * 1024;
    private const int Rgb48PixelBytes = 3 * sizeof(ushort);

    private static bool CanReadFrozenRgb48(BitmapSource source) => Ssse3.IsSupported && Environment.ProcessorCount > 1
        && source.IsFrozen && source.Format == PixelFormats.Rgb48
        && source.PixelWidth <= PackedStripeBytes / Rgb48PixelBytes
        && (long)source.PixelWidth * source.PixelHeight >= 8 * 1024 * 1024;

    private static unsafe WriteableBitmap PrepareFrozenRgb48Channel(BitmapSource source, int channel, CancellationToken token)
    {
        int width = source.PixelWidth, height = source.PixelHeight, sourceStride = width * Rgb48PixelBytes;
        int rowsPerStripe = Math.Max(1, PackedStripeBytes / sourceStride);
        int workers = Math.Min(height, Math.Min(8, Math.Max(1, Environment.ProcessorCount / 2)));
        bool wide = Avx512F.IsSupported && Avx512Vbmi.IsSupported;
        ChannelTarget target = CreateTarget(width, height, 16);
        bool hasPixels = false;
        try
        {
            Parallel.For(0, workers, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                TaskScheduler = TaskScheduler.Default,
                CancellationToken = token,
            }, worker =>
            {
                int first = (int)((long)height * worker / workers);
                int end = (int)((long)height * (worker + 1) / workers);
                byte[] scratch = ArrayPool<byte>.Shared.Rent(Math.Min(rowsPerStripe, end - first) * sourceStride);
                try
                {
                    fixed (byte* packed = scratch)
                    {
                        for (int top = first; top < end;)
                        {
                            token.ThrowIfCancellationRequested();
                            int rows = Math.Min(rowsPerStripe, end - top);
                            source.CopyPixels(new Int32Rect(0, top, width, rows), (IntPtr)packed, rows * sourceStride, sourceStride);
                            WriteRgb48Rows(packed, sourceStride, (byte*)target.Buffer + (long)top * target.Stride,
                                target.Stride, width, rows, channel, wide);
                            top += rows;
                        }
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(scratch); }
            });
            token.ThrowIfCancellationRequested();
            hasPixels = true;
        }
        finally { target.Unlock(hasPixels); }
        target.Bitmap.Freeze();
        return target.Bitmap;
    }

    private static unsafe void ExtractBgr48(HImage source, ChannelTarget target, int channel)
    {
        int middle = source.rows / 2;
        Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2, TaskScheduler = TaskScheduler.Default },
            () => WriteBand(0, middle), () => WriteBand(middle, source.rows));

        void WriteBand(int top, int end) => WriteRgb48Rows((byte*)source.pData + (long)top * source.stride, source.stride,
            (byte*)target.Buffer + (long)top * target.Stride, target.Stride, source.cols, end - top, channel, wide: false);
    }

    private static unsafe void WriteRgb48Rows(byte* input, int sourceStride, byte* output, int targetStride,
        int width, int rows, int channel, bool wide)
    {
        int component = channel * sizeof(ushort);
        var firstMask = ImageChannelProcessor.Bgr48SelectBytes(component, 0);
        var secondMask = ImageChannelProcessor.Bgr48SelectBytes(component, 16);
        var thirdMask = ImageChannelProcessor.Bgr48SelectBytes(component, 32);
        Vector512<byte> wideFirst = wide ? WideSelectBytes(component, 0) : default;
        Vector512<byte> wideSecond = wide ? WideSelectBytes(component, 32) : default;
        for (int row = 0; row < rows; row++, input += sourceStride, output += targetStride)
        {
            ushort* gray = (ushort*)output;
            int x = 0;
            if (wide)
            {
                for (; x <= width - 32; x += 32)
                {
                    // Three 64-byte loads cover exactly thirty-two packed RGB48 pixels.
                    byte* packed = input + x * Rgb48PixelBytes;
                    Vector512<byte> first = Avx512F.LoadVector512(packed);
                    Vector512<byte> middle = Avx512F.LoadVector512(packed + 64);
                    Vector512<byte> last = Avx512F.LoadVector512(packed + 128);
                    Avx.Store(output + x * sizeof(ushort), Avx512Vbmi.PermuteVar64x8x2(first, wideFirst, middle).GetLower());
                    Avx.Store(output + (x + 16) * sizeof(ushort), Avx512Vbmi.PermuteVar64x8x2(middle, wideSecond, last).GetLower());
                }
            }

            for (; x <= width - 8; x += 8)
            {
                byte* samples = input + x * Rgb48PixelBytes;
                var first = Ssse3.Shuffle(Vector128.Load(samples), firstMask);
                var second = Ssse3.Shuffle(Vector128.Load(samples + 16), secondMask);
                var third = Ssse3.Shuffle(Vector128.Load(samples + 32), thirdMask);
                (first | second | third).AsUInt16().Store(gray + x);
            }
            for (; x < width; x++) gray[x] = *(ushort*)(input + x * Rgb48PixelBytes + component);
        }
    }

    private static Vector512<byte> WideSelectBytes(int component, int blockOffset)
    {
        Span<byte> indices = stackalloc byte[Vector512<byte>.Count];
        for (int lane = 0; lane < 16; lane++)
        {
            int offset = blockOffset + lane * Rgb48PixelBytes + component;
            indices[lane * 2] = (byte)offset;
            indices[lane * 2 + 1] = (byte)(offset + 1);
        }
        indices[32..].Clear();
        return Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(indices));
    }

    private static ChannelTarget CreateTarget(int width, int height, int depth)
    {
        PixelFormat format = depth switch
        {
            8 => PixelFormats.Gray8,
            16 => PixelFormats.Gray16,
            _ => throw new NotSupportedException($"Channel preview does not support {depth}-bit pixels."),
        };
        MatType type = MatType.MakeType(GetOpenCvDepth(depth), 1);
        WriteableBitmap bitmap = new(width, height, 96, 96, format, null);
        bitmap.Lock();
        return new(bitmap, bitmap.BackBuffer, bitmap.BackBufferStride, type);
    }

    private static int GetOpenCvDepth(int depth) => depth switch
    {
        8 => MatType.CV_8U,
        16 => MatType.CV_16U,
        _ => throw new NotSupportedException($"Channel preview does not support {depth}-bit pixels."),
    };

    public void Dispose()
    {
        lock (_selectionSync)
        {
            if (_disposed) return;
            _disposed = true;
            _selection?.Cancel();
        }
    }
}
