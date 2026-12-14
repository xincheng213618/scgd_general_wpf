// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Core;
using ColorVision.Engine.Services.Devices.Camera.Local;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Services.POI
{
    internal sealed partial class RawColorMeasurementSource
    {
        private const int Rgb48PixelBytes = 3 * sizeof(ushort);
        private const int MaximumBitmapCropBytes = 8 * 1024 * 1024;
        private const int MaximumBitmapPoints = 256;
        private BitmapSource? bitmap;

        internal bool UsesBackgroundProbe { get; }
        internal bool HasDeferredBitmap => Volatile.Read(ref bitmap) != null;

        internal RawColorMeasurementSource(BitmapSource pixels, ColorCalibrationSnapshot snapshot) : this(snapshot)
        {
            if (!pixels.IsFrozen || pixels.Format != PixelFormats.Rgb48 || pixels.PixelWidth != Width || pixels.PixelHeight != Height
                || Channels != 3 || Bpp != 16 || transform.InterleavedBgr != 0)
                throw new InvalidDataException("当前位图像素不能直接重放此色度校正。");
            bitmap = pixels;
            UsesBackgroundProbe = true;
        }

        internal bool TryGetBitmapMatrixChannel(int channel, [NotNullWhen(true)] out BitmapSource? source,
            out (double Red, double Green, double Blue) factors)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                if ((uint)channel >= (uint)Channels) throw new ArgumentOutOfRangeException(nameof(channel));
                if (bitmap == null || xyz != null || transform.Kind != 0)
                {
                    source = null;
                    factors = default;
                    return false;
                }
                // The decoded snapshot is frozen and owns its samples independently of the file handle.
                source = bitmap;
                int offset = channel * 3;
                factors = (transform.Coefficients[offset], transform.Coefficients[offset + 1], transform.Coefficients[offset + 2]);
                return true;
            }
        }

        internal void CheckActive()
        {
            lock (sync) ThrowIfDisposed();
        }

        internal unsafe bool TryReadBitmapBgr48(ReadOnlySpan<(int X, int Y)> pixels, Span<ushort> bgr, CancellationToken token)
        {
            const int maximumCropBytes = 256 * 1024;
            lock (sync)
            {
                ThrowIfDisposed();
                token.ThrowIfCancellationRequested();
                if (bitmap == null) return false;
                if (bgr.Length != pixels.Length * 3)
                    throw new ArgumentException("The destination must contain three words per profile pixel.", nameof(bgr));

                if (pixels.IsEmpty) return true;
                // Consecutive profile samples usually share a small footprint, even on a diagonal.
                // Sparse jumps start another crop without increasing the scratch requirement.
                byte[]? rented = pixels.Length == 1 ? null : ArrayPool<byte>.Shared.Rent(maximumCropBytes);
                Span<byte> scratch = rented == null ? stackalloc byte[Rgb48PixelBytes] : rented;
                try
                {
                    fixed (byte* packed = scratch)
                    {
                        for (int start = 0; start < pixels.Length;)
                        {
                            token.ThrowIfCancellationRequested();
                            var (x, y) = pixels[start];
                            Validate(x, y);
                            int left = x, right = x, top = y, bottom = y;
                            int end = start + 1;
                            for (; end < pixels.Length; end++)
                            {
                                (x, y) = pixels[end];
                                Validate(x, y);
                                int nextLeft = Math.Min(left, x), nextRight = Math.Max(right, x);
                                int nextTop = Math.Min(top, y), nextBottom = Math.Max(bottom, y);
                                if ((long)(nextRight - nextLeft + 1) * (nextBottom - nextTop + 1) > maximumCropBytes / Rgb48PixelBytes)
                                    break;
                                left = nextLeft;
                                right = nextRight;
                                top = nextTop;
                                bottom = nextBottom;
                            }

                            int width = right - left + 1, height = bottom - top + 1;
                            int stride = width * Rgb48PixelBytes;
                            bitmap.CopyPixels(new Int32Rect(left, top, width, height), (IntPtr)packed, stride * height, stride);
                            for (; start < end; start++)
                            {
                                (x, y) = pixels[start];
                                ushort* rgb = (ushort*)packed + ((y - top) * width + x - left) * 3;
                                int output = start * 3;
                                bgr[output] = rgb[2];
                                bgr[output + 1] = rgb[1];
                                bgr[output + 2] = rgb[0];
                            }
                        }
                    }
                }
                finally
                {
                    if (rented != null) ArrayPool<byte>.Shared.Return(rented);
                }

                token.ThrowIfCancellationRequested();
                return true;
            }

            void Validate(int x, int y)
            {
                if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
                    throw new ArgumentOutOfRangeException(nameof(pixels));
            }
        }

        private byte[] GetRaw(CancellationToken cancellationToken = default)
        {
            if (raw != null) return raw;
            byte[] result = GC.AllocateUninitializedArray<byte>(checked(Width * Height * Rgb48PixelBytes));
            CopyBitmapRaw(bitmap!, new Int32Rect(0, 0, Width, Height), result, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            raw = result;
            bitmap = null;
            return result;
        }

        private unsafe bool TryCalculateBitmapPoints(IReadOnlyList<PoiMeasurementPoint> points, bool preserveNonPositiveValues,
            CancellationToken cancellationToken, [NotNullWhen(true)] out PoiMeasurementResult[]? result)
        {
            result = null;
            if (points.Count > MaximumBitmapPoints) return false;
            Span<Int32Rect> crops = stackalloc Int32Rect[points.Count];
            int remaining = MaximumBitmapCropBytes;
            int maximum = 0;
            for (int index = 0; index < points.Count; index++)
            {
                Int32Rect crop = GetBitmapPointCrop(points[index]);
                long length = (long)crop.Width * crop.Height * Rgb48PixelBytes;
                if (length > remaining) return false;
                crops[index] = crop;
                remaining -= (int)length;
                maximum = Math.Max(maximum, (int)length);
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(maximum);
            try
            {
                PoiOptionsV2 options = Options(preserveNonPositiveValues);
                PoiRequestV1[] requests = new PoiRequestV1[1];
                PoiResultV1[] sample = new PoiResultV1[1];
                result = new PoiMeasurementResult[points.Count];
                for (int index = 0; index < points.Count; index++)
                {
                    Int32Rect crop = crops[index];
                    PoiMeasurementPoint point = points[index];
                    Span<byte> pixels = rented.AsSpan(0, crop.Width * crop.Height * Rgb48PixelBytes);
                    CopyBitmapRaw(bitmap!, crop, pixels, cancellationToken);
                    requests[0] = new PoiRequestV1
                    {
                        Type = (int)point.Shape, X = point.X - crop.X, Y = point.Y - crop.Y,
                        Width = point.Shape == PoiMeasurementShape.Point ? 1 : point.Width,
                        Height = point.Shape == PoiMeasurementShape.Point ? 1 : point.Height,
                    };
                    fixed (byte* pointer = pixels)
                        Check(OpenCVMediaHelper.M_CalculateRawPoiBatchV1(crop.Width, crop.Height, Bpp, (IntPtr)pointer, (ulong)pixels.Length,
                            in transform, requests, 1, in options, sample));
                    result[index] = Convert(sample[0]);
                }
                return true;
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }

        private Int32Rect GetBitmapPointCrop(PoiMeasurementPoint point)
        {
            // Preserve the native shape and inclusion rules within a conservative, clipped box.
            long radiusX = point.Shape == PoiMeasurementShape.Point ? 0 : (point.Width + 1L) / 2;
            long radiusY = point.Shape is PoiMeasurementShape.Point or PoiMeasurementShape.Circle ? radiusX : (point.Height + 1L) / 2;
            int left = (int)Math.Max(0, point.X - radiusX);
            int top = (int)Math.Max(0, point.Y - radiusY);
            int right = (int)Math.Min(Width, point.X + radiusX + 1);
            int bottom = (int)Math.Min(Height, point.Y + radiusY + 1);
            return new Int32Rect(left, top, right - left, bottom - top);
        }

        private bool TryCalculateBitmapRegion(RawPixelRunV1[] runs, bool preserveNonPositiveValues,
            CancellationToken cancellationToken, out PoiMeasurementResult result)
        {
            int left = Width, top = Height, right = 0, bottom = 0;
            foreach (RawPixelRunV1 run in runs)
            {
                left = Math.Min(left, run.StartX); right = Math.Max(right, run.EndX);
                top = Math.Min(top, run.Y); bottom = Math.Max(bottom, run.Y + 1);
            }
            Int32Rect crop = new(left, top, right - left, bottom - top);
            long length = (long)crop.Width * crop.Height * Rgb48PixelBytes;
            if (length > MaximumBitmapCropBytes)
            {
                result = default;
                return false;
            }
            byte[] rented = ArrayPool<byte>.Shared.Rent((int)length);
            try
            {
                Span<byte> pixels = rented.AsSpan(0, (int)length);
                CopyBitmapRaw(bitmap!, crop, pixels, cancellationToken);
                foreach (ref RawPixelRunV1 run in runs.AsSpan())
                {
                    run.Y -= top;
                    run.StartX -= left;
                    run.EndX -= left;
                }
                result = CalculateRegionFromRaw(pixels, crop.Width, crop.Height, runs, preserveNonPositiveValues);
                return true;
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }

        private unsafe PoiMeasurementResult CalculateRegionFromRaw(ReadOnlySpan<byte> pixels, int width, int height,
            RawPixelRunV1[] runs, bool preserveNonPositiveValues)
        {
            PoiOptionsV2 options = Options(preserveNonPositiveValues);
            fixed (byte* pointer = pixels)
            {
                Check(OpenCVMediaHelper.M_CalculateRawRegionV1(width, height, Bpp, (IntPtr)pointer, (ulong)pixels.Length,
                    in transform, runs, (uint)runs.Length, in options, out var result));
                return Convert(result);
            }
        }

        private static unsafe void CopyBitmapRaw(BitmapSource pixels, Int32Rect crop, Span<byte> target, CancellationToken cancellationToken)
        {
            int stride = checked(crop.Width * Rgb48PixelBytes);
            int rowsPerBlock = Math.Clamp((512 * 1024) / stride, 1, crop.Height);
            byte[] staging = ArrayPool<byte>.Shared.Rent(stride * rowsPerBlock);
            int planeBytes = target.Length / 3;
            try
            {
                fixed (byte* destination = target, packed = staging)
                {
                    for (int row = 0; row < crop.Height;)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int rows = Math.Min(rowsPerBlock, crop.Height - row);
                        pixels.CopyPixels(new Int32Rect(crop.X, crop.Y + row, crop.Width, rows), (IntPtr)packed, stride * rows, stride);
                        SplitRgb48(packed, destination + row * crop.Width * sizeof(ushort), planeBytes, crop.Width * rows);
                        row += rows;
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(staging); }
        }

        internal static unsafe void SplitRgb48(byte* source, byte* destination, int planeLength, int pixelCount)
        {
            ushort* packed = (ushort*)source;
            ushort* red = (ushort*)destination;
            ushort* green = (ushort*)(destination + planeLength);
            ushort* blue = (ushort*)(destination + 2 * planeLength);
            int pixel = 0;
            if (Ssse3.IsSupported)
            {
                // Three vectors hold eight packed pixels. Each control word either selects both
                // bytes of one sample or clears that lane for a sample from another vector.
                const ushort clear = 0x8080;
                var redFirst = Vector128.Create((ushort)0x0100, 0x0706, 0x0D0C, clear, clear, clear, clear, clear).AsByte();
                var redSecond = Vector128.Create(clear, clear, clear, 0x0302, 0x0908, 0x0F0E, clear, clear).AsByte();
                var redThird = Vector128.Create(clear, clear, clear, clear, clear, clear, 0x0504, 0x0B0A).AsByte();
                var greenFirst = Vector128.Create((ushort)0x0302, 0x0908, 0x0F0E, clear, clear, clear, clear, clear).AsByte();
                var greenSecond = Vector128.Create(clear, clear, clear, 0x0504, 0x0B0A, clear, clear, clear).AsByte();
                var greenThird = Vector128.Create(clear, clear, clear, clear, clear, 0x0100, 0x0706, 0x0D0C).AsByte();
                var blueFirst = Vector128.Create((ushort)0x0504, 0x0B0A, clear, clear, clear, clear, clear, clear).AsByte();
                var blueSecond = Vector128.Create(clear, clear, 0x0100, 0x0706, 0x0D0C, clear, clear, clear).AsByte();
                var blueThird = Vector128.Create(clear, clear, clear, clear, clear, 0x0302, 0x0908, 0x0F0E).AsByte();

                for (; pixel <= pixelCount - 8; pixel += 8, packed += 24)
                {
                    Vector128<byte> first = Sse2.LoadVector128((byte*)packed);
                    Vector128<byte> second = Sse2.LoadVector128((byte*)(packed + 8));
                    Vector128<byte> third = Sse2.LoadVector128((byte*)(packed + 16));
                    Sse2.Store((byte*)(red + pixel), Gather(redFirst, redSecond, redThird));
                    Sse2.Store((byte*)(green + pixel), Gather(greenFirst, greenSecond, greenThird));
                    Sse2.Store((byte*)(blue + pixel), Gather(blueFirst, blueSecond, blueThird));

                    Vector128<byte> Gather(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c)
                        => Sse2.Or(Sse2.Or(Ssse3.Shuffle(first, a), Ssse3.Shuffle(second, b)), Ssse3.Shuffle(third, c));
                }
            }

            for (; pixel < pixelCount; pixel++, packed += 3)
            {
                red[pixel] = packed[0];
                green[pixel] = packed[1];
                blue[pixel] = packed[2];
            }
        }
    }
}
