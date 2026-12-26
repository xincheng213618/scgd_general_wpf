using ColorVision.Algorithms;
using ColorVision.Core;
using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Algorithms
{
    internal static class ImageAlgorithmInputFactory
    {
        private static readonly Vector512<byte> Rgb24WideSwap = CreateRgb24WideSwap();

        public static AlgorithmInput Acquire(ImageProcessingContext image, string name = "source")
            => CreateInput(AcquireCurrentFrame(image), name);

        private static AlgorithmInput CreateInput((AlgorithmImageBuffer Image, long Revision) frame, string name, string colorSpace = "encoded-device-values")
        {
            return new AlgorithmInput
            {
                Name = name,
                Image = frame.Image,
                Ownership = AlgorithmInputOwnership.Transferred,
                SourceRevision = frame.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ColorSpace = colorSpace,
            };
        }

        public static AlgorithmInput Acquire(
            ImageProcessingContext image,
            ImageSelectionScope? expectedScope,
            string name = "source")
            => ValidateScope(image, expectedScope, Acquire(image, name));

        private static AlgorithmInput ValidateScope(ImageProcessingContext image, ImageSelectionScope? expectedScope, AlgorithmInput input)
        {
            if (expectedScope == null)
            {
                return input;
            }

            bool revisionMatches = long.TryParse(
                input.SourceRevision,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out long revision)
                && revision == expectedScope.SourceRevision;
            bool scopeMatches = image.DocumentInstanceId == expectedScope.DocumentInstanceId
                && revisionMatches
                && input.Image.Width == expectedScope.PixelWidth
                && input.Image.Height == expectedScope.PixelHeight
                && input.Image.DpiX.Equals(expectedScope.DpiX)
                && input.Image.DpiY.Equals(expectedScope.DpiY)
                && image.IsCurrentImageRevision(expectedScope.SourceRevision);
            if (scopeMatches)
            {
                return input;
            }

            input.Image.Dispose();
            throw new InvalidOperationException("The image changed while the ROI was being selected. Select the ROI again on the current image.");
        }

        internal static AlgorithmInput AcquireForRoiStatistics(ImageProcessingContext image, ImageSelectionScope? scope, Int32Rect? region = null)
        {
            if (region == null)
                return ValidateScope(image, scope, CreateInput(AcquireCurrentFrame(image, null, preferOriginalFloat: true), "source"));

            if (scope != null && TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope))
            {
                var frame = AcquireCurrentFrame(image, region, preferOriginalFloat: true);
                if (frame.Revision == scope.SourceRevision && TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope))
                    return CreateInput(frame, "source");

                frame.Image.Dispose();
            }

            throw new InvalidOperationException("The image changed while the ROI was being selected. Select the ROI again on the current image.");
        }

        internal static async ValueTask<AlgorithmInput> AcquireForRingGhostAsync(ImageProcessingContext image, ImageSelectionScope? scope, CancellationToken cancellationToken)
        {
            var calibrated = await TryAcquireLuminanceAsync(image, scope, cancellationToken);
            if (calibrated != null) return calibrated;
            var frame = AcquireCurrentFrame(image, null, preferOriginalFloat: true);
            return ValidateScope(image, scope, CreateInput(frame, "source", frame.Image.Format.IsFloatingPoint() ? "relative-device-values" : "encoded-device-values"));
        }

        internal static async ValueTask<AlgorithmInput?> TryAcquireLuminanceAsync(ImageProcessingContext image, ImageSelectionScope? scope, CancellationToken cancellationToken)
        {
            image.Dispatcher.VerifyAccess();
            cancellationToken.ThrowIfCancellationRequested();
            long revision = image.ImageRevision;
            var provider = image.LuminanceSource;
            if (provider != null && image.ViewBitmapSource is BitmapSource display)
            {
                var luminance = await provider.AcquireLuminanceAsync(display.DpiX, display.DpiY, cancellationToken);
                if (!image.IsCurrentImageRevision(revision) || !ReferenceEquals(provider, image.LuminanceSource))
                {
                    luminance?.Dispose();
                    throw new OperationCanceledException("测量期间图像已切换。", cancellationToken);
                }
                if (luminance != null)
                {
                    if (luminance.Width != display.PixelWidth || luminance.Height != display.PixelHeight)
                    {
                        luminance.Dispose();
                        throw new InvalidOperationException("校准亮度平面与当前图像尺寸不一致。");
                    }
                    return ValidateScope(image, scope, CreateInput((luminance, revision), "source", AlgorithmInput.CieLuminance));
                }
            }
            return null;
        }

        /// <summary>Read only the requested original pixels, independent of the selected display layer.</summary>
        internal static async ValueTask<AlgorithmInput?> TryAcquireLuminanceRegionAsync(ImageProcessingContext image, Int32Rect region, CancellationToken cancellationToken)
        {
            image.Dispatcher.VerifyAccess();
            cancellationToken.ThrowIfCancellationRequested();
            var provider = image.LuminanceSource;
            if (provider == null || image.ProfileMeasurementSources is not { Count: > 0 } sources) return null;
            var scope = TransientRoiSelectionSession.CaptureSourceScope(image)
                ?? throw new InvalidOperationException("当前图像没有可读取的亮度数据。");
            if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0
                || region.Width > scope.PixelWidth - region.X || region.Height > scope.PixelHeight - region.Y)
                throw new ArgumentOutOfRangeException(nameof(region), "亮度取样区域须在原图内。");

            // CVCIE offers a dedicated Y plane. CVRAW and embedded sources replay XYZ at the requested pixels.
            var option = sources.FirstOrDefault(item => item.Name == "CIE Y") ?? sources[0];
            byte[] data = await Task.Run(() => ReadLuminanceRegion(option, scope, region, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)
                || !ReferenceEquals(provider, image.LuminanceSource) || !ReferenceEquals(sources, image.ProfileMeasurementSources))
                throw new OperationCanceledException("测量期间图像已切换。", cancellationToken);
            var buffer = new AlgorithmImageBuffer(region.Width, region.Height, region.Width * sizeof(float),
                AlgorithmImageFormat.Gray32Float, data, scope.DpiX, scope.DpiY);
            return CreateInput((buffer, scope.SourceRevision), "source", AlgorithmInput.CieLuminance);
        }

        private static byte[] ReadLuminanceRegion(ImageProfileSourceOption option, ImageSelectionScope scope, Int32Rect region, CancellationToken token)
        {
            using var source = option.Open(token);
            if (source.Width != scope.PixelWidth || source.Height != scope.PixelHeight)
                throw new InvalidOperationException("校准亮度平面与当前图像尺寸不一致。");
            // Case is significant: CIE y is chromaticity, and RGB-derived Luminance is not measured Y.
            int channel = Enumerable.Range(0, source.ChannelNames.Count).FirstOrDefault(i => source.ChannelNames[i] == "CIE Y", -1);
            if (channel < 0) throw new InvalidOperationException("当前剖面数据缺少校准亮度 Y。");
            int channels = source.RawChannelCount;
            byte[] data = GC.AllocateUninitializedArray<byte>(checked(region.Width * region.Height * sizeof(float)));
            Span<float> luminance = MemoryMarshal.Cast<byte, float>(data.AsSpan());
            var pixels = new (int X, int Y)[Math.Min(1024, luminance.Length)];
            var samples = new double[checked(pixels.Length * channels)];
            for (int first = 0; first < luminance.Length; first += pixels.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(pixels.Length, luminance.Length - first);
                for (int i = 0; i < count; i++)
                    pixels[i] = (region.X + (first + i) % region.Width, region.Y + (first + i) / region.Width);
                if (source is IBatchedImageProfileMeasurementSource batch)
                    batch.ReadPixels(pixels.AsMemory(0, count), samples.AsMemory(0, count * channels));
                else
                    for (int i = 0; i < count; i++)
                        for (int c = 0; c < channels; c++)
                            samples[i * channels + c] = source.Read(pixels[i].X, pixels[i].Y, c);
                for (int i = 0; i < count; i++)
                    luminance[first + i] = (float)source.GetChannelValue(channel, samples.AsSpan(i * channels, channels));
            }
            return data;
        }

        /// <summary>
        /// Captures the shared document revision without materializing a native frame when the
        /// host supports source-state capture. WPF still owns channel, alpha and palette semantics.
        /// </summary>
        public static (AlgorithmImageBuffer Image, long Revision) AcquireCurrentFrame(ImageProcessingContext image)
            => AcquireCurrentFrame(image, null);

        public static (AlgorithmImageBuffer Image, long Revision) AcquireCurrentFrame(ImageProcessingContext image, Int32Rect? region)
            => AcquireCurrentFrame(image, region, preferOriginalFloat: false);

        private static (AlgorithmImageBuffer Image, long Revision) AcquireCurrentFrame(
            ImageProcessingContext image, Int32Rect? region, bool preferOriginalFloat)
        {
            ArgumentNullException.ThrowIfNull(image);
            if (!image.Dispatcher.CheckAccess())
                return image.Dispatcher.Invoke(() => AcquireCurrentFrameCore(image, region, preferOriginalFloat));
            return AcquireCurrentFrameCore(image, region, preferOriginalFloat);
        }

        private static (AlgorithmImageBuffer Image, long Revision) AcquireCurrentFrameCore(
            ImageProcessingContext image, Int32Rect? region, bool preferOriginalFloat)
        {
            if (image.CaptureSourceState() is { } state)
            {
                BitmapSource capturedSource = state.Source as BitmapSource
                    ?? throw new InvalidOperationException("The current image has no WPF bitmap source.");
                return CopyCurrentSource(image, capturedSource, state.Revision, region, preferOriginalFloat);
            }

            // Older hosts provide only native leases. Keep their lifetime and layout validation.
            using ImageFrameLease? lease = image.AcquireImageFrame();
            if (lease == null) throw new InvalidOperationException("The current image has no readable source frame.");
            BitmapSource source = image.ViewBitmapSource as BitmapSource
                ?? throw new InvalidOperationException("The current image has no WPF bitmap source.");
            if (source.PixelWidth != lease.Width || source.PixelHeight != lease.Height)
                throw new InvalidOperationException("The WPF source and leased frame dimensions do not match.");

            return CopyCurrentSource(image, source, lease.Revision, region, preferOriginalFloat);
        }

        private static (AlgorithmImageBuffer Image, long Revision) CopyCurrentSource(
            ImageProcessingContext image, BitmapSource source, long revision, Int32Rect? region, bool preferOriginalFloat)
        {
            // A TIFF can retain raw Float32 pixels behind its normalized Gray16 display.
            // Use the display DPI for ROI coordinates and the original samples for measurement.
            BitmapSource pixels = preferOriginalFloat && source.Format == PixelFormats.Gray16
                && image.GetOriginalGray32Float() is { } original
                && original.PixelWidth == source.PixelWidth && original.PixelHeight == source.PixelHeight
                ? original : source;
            AlgorithmImageBuffer buffer = Copy(pixels, region, source.DpiX, source.DpiY);
            if (!image.IsCurrentImageRevision(revision) || !ReferenceEquals(image.ViewBitmapSource, source))
            {
                buffer.Dispose();
                throw new InvalidOperationException("The source image changed while its algorithm snapshot was being captured.");
            }
            return (buffer, revision);
        }

        /// <summary>
        /// Copies a native buffer whose layout has already been normalized to the declared canonical format.
        /// HImage does not carry RGB/BGR, BGRX or alpha-mode metadata, so callers must declare the format.
        /// </summary>
        public static AlgorithmImageBuffer Copy(HImage image, AlgorithmImageFormat format, double dpiX = 96, double dpiY = 96)
        {
            if (image.pData == IntPtr.Zero || image.rows <= 0 || image.cols <= 0)
                throw new ArgumentException("HImage must contain a nonempty pixel buffer with positive dimensions.", nameof(image));
            if (format.Channels() != image.channels || format.BitsPerChannel() != image.depth)
                throw new ArgumentException($"Declared format {format} does not match HImage depth={image.depth}, channels={image.channels}.", nameof(format));
            int rowBytes = checked(image.cols * format.BytesPerPixel());
            int sourceStride = image.stride == 0 ? rowBytes : image.stride;
            if (sourceStride < rowBytes)
                throw new ArgumentException("HImage stride must be zero or at least the size of one pixel row.", nameof(image));
            byte[] data = GC.AllocateUninitializedArray<byte>(checked(rowBytes * image.rows));
            if (sourceStride == rowBytes)
                Marshal.Copy(image.pData, data, 0, data.Length);
            else
                for (int row = 0; row < image.rows; row++)
                    Marshal.Copy(new IntPtr(checked(image.pData.ToInt64() + (long)row * sourceStride)), data, row * rowBytes, rowBytes);
            return new AlgorithmImageBuffer(image.cols, image.rows, rowBytes, format, data, dpiX, dpiY);
        }

        public static AlgorithmImageBuffer Copy(BitmapSource image) => Copy(image, null);

        public static AlgorithmImageBuffer Copy(BitmapSource image, Int32Rect? region)
        {
            ArgumentNullException.ThrowIfNull(image);
            return Copy(image, region, image.DpiX, image.DpiY);
        }

        private static AlgorithmImageBuffer Copy(BitmapSource image, Int32Rect? region, double dpiX, double dpiY)
        {
            Int32Rect bounds = region ?? new Int32Rect(0, 0, image.PixelWidth, image.PixelHeight);
            int width = bounds.Width, height = bounds.Height;
            PixelFormat sourceFormat = image.Format;
            if (sourceFormat == PixelFormats.Indexed8) return CopyIndexed8(image, bounds);

            AlgorithmImageFormat format = FromPixelFormat(sourceFormat);
            int stride = checked(width * format.BytesPerPixel());
            byte[] data = GC.AllocateUninitializedArray<byte>(checked(stride * height));
            image.CopyPixels(bounds, data, stride, 0);
            NormalizePackedPixels(data, sourceFormat, width, height, stride, format.BytesPerPixel());
            return new AlgorithmImageBuffer(width, height, stride, format, data, dpiX, dpiY);
        }

        internal static unsafe void NormalizePackedPixels(byte[] data, PixelFormat sourceFormat, int width, int height,
            int stride, int pixelBytes)
        {
            if (sourceFormat == PixelFormats.Rgb24) SwapRedBlue24(data);
            else if (sourceFormat == PixelFormats.Rgb48 || sourceFormat == PixelFormats.Rgba64)
            {
                fixed (byte* pixels = data)
                    CopyColor16(pixels, stride, pixels, stride, width, height, pixelBytes);
            }
            else if (sourceFormat == PixelFormats.Bgr32) SetOpaqueAlpha(data);
            else if (sourceFormat == PixelFormats.Pbgra32) UnpremultiplyAlpha(data);
        }

        public static unsafe WriteableBitmap ToWriteableBitmap(AlgorithmImageBuffer image)
        {
            using MemoryHandle pin = image.Data.Pin();
            return CopyToBitmap((IntPtr)pin.Pointer, image.Stride, image.Width, image.Height, image.Format, image.DpiX, image.DpiY);
        }

        // Copy synchronously while the caller owns the pinned buffer or native Mat.
        internal static unsafe WriteableBitmap CopyToBitmap(IntPtr data, int stride, int width, int height,
            AlgorithmImageFormat format, double dpiX, double dpiY)
        {
            WriteableBitmap bitmap = new(width, height, dpiX, dpiY, ToPixelFormat(format), null);
            Int32Rect bounds = new(0, 0, width, height);
            if (format is AlgorithmImageFormat.Bgr48 or AlgorithmImageFormat.Bgra64)
            {
                bitmap.Lock();
                try
                {
                    CopyColor16((byte*)data, stride, (byte*)bitmap.BackBuffer, bitmap.BackBufferStride,
                        width, height, format.BytesPerPixel());
                    bitmap.AddDirtyRect(bounds);
                }
                finally { bitmap.Unlock(); }
            }
            else
            {
                bitmap.WritePixels(bounds, data, checked(stride * (height - 1) + width * format.BytesPerPixel()), stride);
            }
            return bitmap;
        }

        // Supports disjoint output and in-place normalization of a private snapshot.
        internal static unsafe void CopyColor16(byte* sourceBase, int sourceStride, byte* destinationBase, int destinationStride,
            int width, int height, int pixelBytes, CancellationToken cancellationToken = default)
        {
            Vector128<byte> swap = pixelBytes == 6
                ? Vector128.Create((byte)4, 5, 2, 3, 0, 1, 10, 11, 8, 9, 6, 7, 128, 128, 128, 128)
                : Vector128.Create((byte)4, 5, 2, 3, 0, 1, 6, 7, 12, 13, 10, 11, 8, 9, 14, 15);
            for (int y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte* source = sourceBase + (long)y * sourceStride;
                byte* destination = destinationBase + (long)y * destinationStride;
                int x = 0;
                if (Ssse3.IsSupported)
                {
                    if (pixelBytes == 6)
                    {
                        // A 16-byte load needs three valid 6-byte pixels. Emit exactly two pixels.
                        for (; x + 2 < width; x += 2)
                        {
                            Vector128<byte> pixels = Ssse3.Shuffle(Unsafe.ReadUnaligned<Vector128<byte>>(source), swap);
                            Unsafe.WriteUnaligned(destination, pixels.AsUInt64().GetElement(0));
                            Unsafe.WriteUnaligned(destination + 8, pixels.AsUInt32().GetElement(2));
                            source += 12;
                            destination += 12;
                        }
                    }
                    else
                    {
                        for (; x + 1 < width; x += 2)
                        {
                            Vector128<byte> pixels = Ssse3.Shuffle(Unsafe.ReadUnaligned<Vector128<byte>>(source), swap);
                            Unsafe.WriteUnaligned(destination, pixels);
                            source += 16;
                            destination += 16;
                        }
                    }
                }
                for (; x < width; x++)
                {
                    byte blueLow = source[0];
                    byte blueHigh = source[1];
                    destination[0] = source[4];
                    destination[1] = source[5];
                    destination[2] = source[2];
                    destination[3] = source[3];
                    destination[4] = blueLow;
                    destination[5] = blueHigh;
                    if (pixelBytes == 8)
                    {
                        destination[6] = source[6];
                        destination[7] = source[7];
                    }
                    source += pixelBytes;
                    destination += pixelBytes;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        public static AlgorithmImageFormat FromPixelFormat(PixelFormat format)
        {
            if (format == PixelFormats.Gray8) return AlgorithmImageFormat.Gray8;
            if (format == PixelFormats.Indexed8) return AlgorithmImageFormat.Bgra32;
            if (format == PixelFormats.Gray16) return AlgorithmImageFormat.Gray16;
            if (format == PixelFormats.Gray32Float) return AlgorithmImageFormat.Gray32Float;
            if (format == PixelFormats.Bgr24 || format == PixelFormats.Rgb24) return AlgorithmImageFormat.Bgr24;
            if (format == PixelFormats.Rgb48) return AlgorithmImageFormat.Bgr48;
            if (format == PixelFormats.Bgr32 || format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32) return AlgorithmImageFormat.Bgra32;
            if (format == PixelFormats.Rgba64) return AlgorithmImageFormat.Bgra64;
            throw new NotSupportedException($"Unsupported pixel format: {format}.");
        }

        public static PixelFormat ToPixelFormat(AlgorithmImageFormat format) => format switch
        {
            AlgorithmImageFormat.Gray8 => PixelFormats.Gray8,
            AlgorithmImageFormat.Gray16 => PixelFormats.Gray16,
            AlgorithmImageFormat.Gray32Float => PixelFormats.Gray32Float,
            AlgorithmImageFormat.Bgr24 => PixelFormats.Bgr24,
            AlgorithmImageFormat.Bgr48 => PixelFormats.Rgb48,
            AlgorithmImageFormat.Bgra32 => PixelFormats.Bgra32,
            AlgorithmImageFormat.Bgra64 => PixelFormats.Rgba64,
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };

        private static AlgorithmImageBuffer CopyIndexed8(BitmapSource image, Int32Rect bounds)
        {
            BitmapPalette palette = image.Palette
                ?? throw new NotSupportedException("Indexed8 input requires a palette.");
            int pixelCount = checked(bounds.Width * bounds.Height);
            int targetStride = checked(bounds.Width * 4);
            byte[] data = GC.AllocateUninitializedArray<byte>(checked(targetStride * bounds.Height));
            // Each forward BGRA write ends before the next index in the tail of the output buffer.
            int indicesOffset = data.Length - pixelCount;
            image.CopyPixels(bounds, data, bounds.Width, indicesOffset);
            var colors = palette.Colors;
            Span<uint> paletteValues = stackalloc uint[colors.Count];
            for (int i = 0; i < paletteValues.Length; i++)
            {
                Color color = colors[i];
                paletteValues[i] = color.B | (uint)color.G << 8 | (uint)color.R << 16 | (uint)color.A << 24;
            }
            ReadOnlySpan<byte> indices = data.AsSpan(indicesOffset);
            Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(data.AsSpan());
            for (int i = 0; i < pixels.Length; i++)
            {
                int index = indices[i];
                if (index >= paletteValues.Length)
                    throw new InvalidOperationException($"Indexed8 palette has no entry for index {index}.");
                pixels[i] = paletteValues[index];
            }
            return new AlgorithmImageBuffer(bounds.Width, bounds.Height, targetStride, AlgorithmImageFormat.Bgra32, data, image.DpiX, image.DpiY);
        }

        private static void SetOpaqueAlpha(byte[] data)
        {
            const uint opaque = 0xff000000;
            Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(data.AsSpan());
            int offset = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<uint> alpha = Vector128.Create(opaque);
                Span<Vector128<uint>> blocks = MemoryMarshal.Cast<uint, Vector128<uint>>(pixels);
                for (int i = 0; i < blocks.Length; i++) blocks[i] |= alpha;
                offset = blocks.Length * Vector128<uint>.Count;
            }
            for (; offset < pixels.Length; offset++) pixels[offset] |= opaque;
        }

        private static void UnpremultiplyAlpha(byte[] data)
        {
            Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(data.AsSpan());
            byte[] values = StraightColorTable.Values;
            for (int i = 0; i < pixels.Length; i++)
            {
                uint pixel = pixels[i];
                int alpha = (int)(pixel >> 24);
                if (alpha == byte.MaxValue) continue;
                if (alpha == 0)
                {
                    pixels[i] = 0;
                    continue;
                }
                int offset = alpha << 8;
                pixels[i] = (pixel & 0xff000000u) | values[offset + (byte)pixel]
                    | (uint)values[offset + (byte)(pixel >> 8)] << 8
                    | (uint)values[offset + (byte)(pixel >> 16)] << 16;
            }
        }

        private static class StraightColorTable
        {
            public static readonly byte[] Values = Build();

            private static byte[] Build()
            {
                var values = new byte[256 * 256];
                // Partial-alpha rows preserve the integer rounding and clamping of the scalar conversion.
                for (int alpha = 1; alpha < byte.MaxValue; alpha++)
                for (int component = 0; component <= byte.MaxValue; component++)
                    values[(alpha << 8) + component] = (byte)Math.Min(byte.MaxValue, (component * byte.MaxValue + alpha / 2) / alpha);
                return values;
            }
        }

        internal static void SwapRedBlue24(Span<byte> data)
        {
            int offset = 0;
            if (Avx512Vbmi.IsSupported && data.Length >= Vector512<byte>.Count)
            {
                Vector512<byte> swap = Rgb24WideSwap;
                // Write 16 full pixels. Leave the bytes needed by the next load untouched.
                for (; offset <= data.Length - Vector512<byte>.Count; offset += 48)
                {
                    ref byte start = ref data[offset];
                    Vector512<byte> pixels = Unsafe.ReadUnaligned<Vector512<byte>>(ref start);
                    Vector512<byte> converted = Avx512Vbmi.PermuteVar64x8(pixels, swap);
                    Unsafe.WriteUnaligned(ref start, converted.GetLower());
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref start, 32), converted.GetUpper().GetLower());
                }
            }
            if (Ssse3.IsSupported)
            {
                Vector128<byte> swap = Vector128.Create((byte)2, 1, 0, 5, 4, 3, 8, 7, 6, 11, 10, 9, 128, 128, 128, 128);
                // The packed snapshot is contiguous. Store four pixels and leave the next input bytes untouched.
                for (; offset <= data.Length - Vector128<byte>.Count; offset += 12)
                {
                    Vector128<byte> pixels = Ssse3.Shuffle(Unsafe.ReadUnaligned<Vector128<byte>>(ref data[offset]), swap);
                    Unsafe.WriteUnaligned(ref data[offset], pixels.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(ref data[offset + 8], pixels.AsUInt32().GetElement(2));
                }
            }
            for (; offset < data.Length; offset += 3)
                (data[offset], data[offset + 2]) = (data[offset + 2], data[offset]);
        }

        private static Vector512<byte> CreateRgb24WideSwap()
        {
            Span<byte> order = stackalloc byte[Vector512<byte>.Count];
            for (int pixel = 0; pixel < 63; pixel += 3)
            {
                order[pixel] = (byte)(pixel + 2);
                order[pixel + 1] = (byte)(pixel + 1);
                order[pixel + 2] = (byte)pixel;
            }
            order[63] = 63;
            return Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(order));
        }
    }
}
