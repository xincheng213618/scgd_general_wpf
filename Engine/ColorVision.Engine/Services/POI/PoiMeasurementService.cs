using ColorVision.Core;
using ColorVision.ImageEditor.Draw;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.FileIO;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace ColorVision.Engine.Services.POI
{
    public enum PoiMeasurementShape
    {
        Point,
        Circle,
        Rect,
        Ellipse
    }

    public readonly record struct PoiMeasurementPoint(
        int X,
        int Y,
        int Width,
        int Height,
        PoiMeasurementShape Shape);

    public readonly record struct PoiMeasurementResult(
        float X,
        float Y,
        float Z,
        float ChromaX,
        float ChromaY,
        float U,
        float V,
        float Cct,
        float Wave);

    /// <summary>
    /// Owns one managed planar CIE image. The array is pinned only while a native POI call is running.
    /// </summary>
    public sealed class PoiMeasurementBuffer : IDisposable
    {
        private readonly object sync = new();
        private byte[]? data;
        internal RawColorMeasurementSource? RawSource { get; }

        internal PoiMeasurementBuffer(CVCIEFile raw, ColorCalibrationSnapshot snapshot)
            : this(new RawColorMeasurementSource(raw, snapshot)) { }

        internal PoiMeasurementBuffer(RawColorMeasurementSource raw)
        {
            RawSource = raw;
            Width = raw.Width; Height = raw.Height; BitsPerChannel = 32; Channels = raw.Channels;
        }

        public PoiMeasurementBuffer(byte[] data, int width, int height, int bitsPerChannel, int channels)
        {
            ArgumentNullException.ThrowIfNull(data);
            PoiMeasurementService.ValidateLayout(width, height, bitsPerChannel, channels, data.LongLength);
            this.data = data;
            Width = width;
            Height = height;
            BitsPerChannel = bitsPerChannel;
            Channels = channels;
        }

        public int Width { get; }
        public int Height { get; }
        public int BitsPerChannel { get; }
        public int Channels { get; }

        // The planar snapshot is immutable. A second wrapper keeps the array alive without
        // sharing the lock used to borrow or dispose the view's original buffer.
        internal PoiMeasurementBuffer? SharePlanarData()
        {
            if (RawSource != null) return null;
            lock (sync)
            {
                byte[] current = data ?? throw new ObjectDisposedException(nameof(PoiMeasurementBuffer));
                return new PoiMeasurementBuffer(current, Width, Height, BitsPerChannel, Channels);
            }
        }

        internal unsafe T Borrow<T>(Func<IntPtr, long, T> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            if (RawSource != null) return RawSource.BorrowXyz(action);
            lock (sync)
            {
                byte[] current = data ?? throw new ObjectDisposedException(nameof(PoiMeasurementBuffer));
                fixed (byte* pointer = current)
                {
                    return action((IntPtr)pointer, current.LongLength);
                }
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                data = null;
                RawSource?.Dispose();
            }
        }
    }

    /// <summary>
    /// The single Engine boundary for standard, unfiltered POI measurement.
    /// </summary>
    public static class PoiMeasurementService
    {
        internal static unsafe PoiMeasurementResult CalculateRegion(PoiMeasurementBuffer buffer, ClosedPixelRegion region, bool preserveNonPositiveValues)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentNullException.ThrowIfNull(region);
            if (buffer.RawSource != null) return buffer.RawSource.CalculateRegion(region, preserveNonPositiveValues);
            return buffer.Borrow((pointer, length) => CalculateRegionCore(pointer, buffer.Width, buffer.Height, buffer.Channels,
                region.GetRuns(buffer.Width, buffer.Height), preserveNonPositiveValues));
        }

        internal static PoiMeasurementResult CalculateCroppedRegion(IntPtr pointer, int channels, System.Windows.Int32Rect crop,
            IEnumerable<PixelRowRun> originalRuns, bool preserveNonPositiveValues)
            => CalculateRegionCore(pointer, crop.Width, crop.Height, channels, originalRuns,
                preserveNonPositiveValues, offsetX: crop.X, offsetY: crop.Y);

        internal static IEnumerable<PixelRowRun> GetEllipseRuns(PoiMeasurementPoint point, int width, int height)
            => ClosedPixelRegion.Ellipse(new System.Windows.Point(point.X, point.Y), point.Width / 2.0, point.Height / 2.0)
                .GetRuns(width, height);

        internal static unsafe PoiMeasurementResult CalculateRegionCore(IntPtr pointer, int width, int height, int channels,
            IEnumerable<PixelRowRun> runs, bool preserveNonPositiveValues, int offsetX = 0, int offsetY = 0)
        {
            byte* source = (byte*)pointer;
            long plane = (long)width * height;
            double x = 0, y = 0, z = 0;
            long count = 0;
            foreach (PixelRowRun run in runs)
            {
                if ((uint)(run.Y - offsetY) >= (uint)height || run.StartX < offsetX || run.EndX - offsetX > width)
                    throw new ArgumentOutOfRangeException(nameof(runs), "The measurement region extends outside the pixel buffer.");
                long offset = (long)(run.Y - offsetY) * width - offsetX;
                for (int column = run.StartX; column < run.EndX; column++)
                {
                    long index = offset + column;
                    if (channels == 1) y += Unsafe.ReadUnaligned<float>(source + index * sizeof(float));
                    else
                    {
                        x += Unsafe.ReadUnaligned<float>(source + index * sizeof(float));
                        y += Unsafe.ReadUnaligned<float>(source + (plane + index) * sizeof(float));
                        z += Unsafe.ReadUnaligned<float>(source + (plane * 2 + index) * sizeof(float));
                    }
                    count++;
                }
            }
            if (count == 0) throw new ArgumentException("该封闭区域内没有可测量的图像像素。");
            // Reuse the native POI color formulas and non-positive policy without changing its ABI.
            float* averages = stackalloc float[3];
            averages[0] = (float)((channels == 1 ? y : x) / count);
            averages[1] = (float)(y / count);
            averages[2] = (float)(z / count);
            return CalculateCore((IntPtr)averages, channels * sizeof(float), 1, 1, 32, channels,
                new[] { new PoiMeasurementPoint(0, 0, 1, 1, PoiMeasurementShape.Point) }, preserveNonPositiveValues)[0];
        }

        internal static PoiMeasurementResult[] CalculateRaw(PoiMeasurementBuffer buffer, IReadOnlyList<PoiMeasurementPoint> points)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (buffer.RawSource != null) return buffer.RawSource.Calculate(points, true);
            return buffer.Borrow((pointer, length) => CalculateCore(pointer, length, buffer.Width, buffer.Height,
                buffer.BitsPerChannel, buffer.Channels, points, true));
        }

        internal static unsafe PoiMeasurementResult CalculateColorMetrics(double x, double y, double z)
        {
            double scale = Math.Max(x, Math.Max(y, z));
            if (!double.IsFinite(scale) || scale <= 0)
                return new(0, 0, 0, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN);

            float* xyz = stackalloc float[] { (float)(x / scale), (float)(y / scale), (float)(z / scale) };
            return CalculateCore((IntPtr)xyz, 3 * sizeof(float), 1, 1, 32, 3,
                new[] { new PoiMeasurementPoint(0, 0, 1, 1, PoiMeasurementShape.Point) }, true)[0];
        }

        public static PoiMeasurementResult[] Calculate(
            PoiMeasurementBuffer buffer,
            IReadOnlyList<PoiMeasurementPoint> points)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (buffer.RawSource != null) return buffer.RawSource.Calculate(points, false);
            return buffer.Borrow((pointer, length) => Calculate(
                pointer,
                length,
                buffer.Width,
                buffer.Height,
                buffer.BitsPerChannel,
                buffer.Channels,
                points));
        }

        public static PoiMeasurementResult Calculate(
            PoiMeasurementBuffer buffer,
            PoiMeasurementPoint point)
        {
            PoiMeasurementResult[] results = Calculate(buffer, new[] { point });
            return results[0];
        }

        public static PoiMeasurementResult[] Calculate(
            IntPtr cieData,
            long cieByteLength,
            int width,
            int height,
            int bitsPerChannel,
            int channels,
            IReadOnlyList<PoiMeasurementPoint> points)
            => CalculateCore(cieData, cieByteLength, width, height, bitsPerChannel, channels, points, false);

        internal static PoiMeasurementResult[] CalculateCalibratedRaw(
            IntPtr rawData, long rawByteLength, ColorCalibrationSnapshot snapshot, IReadOnlyList<PoiMeasurementPoint> points,
            bool preserveNonPositiveValues = false)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(points);
            snapshot.Validate();
            if (!snapshot.CanReplay) throw new InvalidOperationException("CVRAW 中的参数对应基础校正后的图像，当前 RAW 不可直接回放；请先执行本地校正。");
            if (rawData == IntPtr.Zero) throw new ArgumentException("RAW pointer cannot be null.", nameof(rawData));
            long requiredLength = checked((long)snapshot.Width * snapshot.Height * snapshot.Channels * (snapshot.RawBpp / 8));
            if (rawByteLength < requiredLength) throw new ArgumentException("RAW buffer is smaller than its calibration layout.", nameof(rawByteLength));
            if (points.Count == 0) return Array.Empty<PoiMeasurementResult>();
            PoiRequestV1[] requests = CreateRequests(points, snapshot.Width, snapshot.Height);
            PoiResultV1[] results = new PoiResultV1[points.Count];
            PoiOptionsV2 options = PoiOptionsV2.Create();
            if (preserveNonPositiveValues) options.Flags = PoiOptionsFlagsV2.PreserveNonPositiveValues;
            RawColorTransformV1 transform = snapshot.ToNative();
            int result = OpenCVMediaHelper.M_CalculateRawPoiBatchV1(snapshot.Width, snapshot.Height, snapshot.RawBpp,
                rawData, checked((ulong)rawByteLength), in transform, requests, checked((uint)requests.Length), in options, results);
            if (result != OpenCVCalibration.PoiOk)
                throw new InvalidOperationException($"Native RAW batch POI calculation failed with error code {result}.");
            return ConvertResults(results);
        }

        internal static PoiMeasurementResult[] CalculateCore(
            IntPtr cieData,
            long cieByteLength,
            int width,
            int height,
            int bitsPerChannel,
            int channels,
            IReadOnlyList<PoiMeasurementPoint> points,
            bool preserveNonPositiveValues)
        {
            ArgumentNullException.ThrowIfNull(points);
            ValidateLayout(width, height, bitsPerChannel, channels, cieByteLength);
            if (cieData == IntPtr.Zero) throw new ArgumentException("CIE data pointer cannot be null.", nameof(cieData));
            if (points.Count == 0) return Array.Empty<PoiMeasurementResult>();

            if (System.Linq.Enumerable.Any(points, point => point.Shape == PoiMeasurementShape.Ellipse))
            {
                var mixed = new PoiMeasurementResult[points.Count];
                for (int i = 0; i < points.Count; i++)
                {
                    PoiMeasurementPoint point = points[i];
                    ValidatePoint(point, width, height, i);
                    mixed[i] = point.Shape == PoiMeasurementShape.Ellipse
                        ? CalculateRegionCore(cieData, width, height, channels, GetEllipseRuns(point, width, height), preserveNonPositiveValues)
                        : CalculateCore(cieData, cieByteLength, width, height, bitsPerChannel, channels, new[] { point }, preserveNonPositiveValues)[0];
                }
                return mixed;
            }

            PoiRequestV1[] requests = CreateRequests(points, width, height);

            PoiResultV1[] nativeResults = new PoiResultV1[points.Count];
            PoiOptionsV2 options = PoiOptionsV2.Create();
            if (preserveNonPositiveValues) options.Flags = PoiOptionsFlagsV2.PreserveNonPositiveValues;
            int result = OpenCVCalibration.M_CalculatePoiBatchV2(
                width,
                height,
                bitsPerChannel,
                channels,
                cieData,
                checked((ulong)cieByteLength / sizeof(float)),
                requests,
                checked((uint)requests.Length),
                in options,
                nativeResults);
            if (result != OpenCVCalibration.PoiOk)
            {
                throw new InvalidOperationException($"Native batch POI calculation failed with error code {result}.");
            }

            return ConvertResults(nativeResults);
        }

        private static PoiRequestV1[] CreateRequests(IReadOnlyList<PoiMeasurementPoint> points, int width, int height)
        {
            PoiRequestV1[] requests = new PoiRequestV1[points.Count];
            for (int index = 0; index < points.Count; index++)
            {
                PoiMeasurementPoint point = points[index];
                ValidatePoint(point, width, height, index);
                requests[index] = new PoiRequestV1
                {
                    Type = ToNativeType(point.Shape), X = point.X, Y = point.Y,
                    Width = point.Shape == PoiMeasurementShape.Point ? 1 : point.Width,
                    Height = point.Shape == PoiMeasurementShape.Point ? 1 : point.Height
                };
            }
            return requests;
        }

        private static PoiMeasurementResult[] ConvertResults(PoiResultV1[] nativeResults)
        {
            PoiMeasurementResult[] results = new PoiMeasurementResult[nativeResults.Length];
            for (int index = 0; index < nativeResults.Length; index++)
            {
                PoiResultV1 native = nativeResults[index];
                results[index] = new PoiMeasurementResult(
                    native.X,
                    native.Y,
                    native.Z,
                    native.ChromaX,
                    native.ChromaY,
                    native.u,
                    native.v,
                    native.Cct,
                    native.Wave);
            }
            return results;
        }

        internal static void ValidateLayout(int width, int height, int bitsPerChannel, int channels, long cieByteLength)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            if (bitsPerChannel != 32)
            {
                throw new NotSupportedException($"POI measurement requires 32-bit floating-point CIE data; received {bitsPerChannel} bits.");
            }
            if (channels is not (1 or 3))
            {
                throw new NotSupportedException($"POI measurement supports one or three CIE channels; received {channels}.");
            }

            long requiredLength = checked((long)width * height * channels * sizeof(float));
            if (cieByteLength < requiredLength || cieByteLength % sizeof(float) != 0)
            {
                throw new ArgumentException(
                    $"CIE buffer length is invalid. At least {requiredLength} bytes are required; received {cieByteLength}.",
                    nameof(cieByteLength));
            }
        }

        private static void ValidatePoint(PoiMeasurementPoint point, int width, int height, int index)
        {
            if (point.X < 0 || point.X >= width || point.Y < 0 || point.Y >= height)
            {
                throw new ArgumentOutOfRangeException(nameof(point), $"POI {index} center ({point.X}, {point.Y}) is outside the image.");
            }
            if (point.Width <= 0 || point.Height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(point), $"POI {index} dimensions must be positive.");
            }
        }

        private static int ToNativeType(PoiMeasurementShape shape)
        {
            return shape switch
            {
                PoiMeasurementShape.Point => 0,
                PoiMeasurementShape.Circle => 1,
                PoiMeasurementShape.Rect => 2,
                _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unsupported POI shape.")
            };
        }
    }
}
