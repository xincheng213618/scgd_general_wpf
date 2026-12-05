using ColorVision.Core;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.FileIO;
using ColorVision.ImageEditor.Draw;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace ColorVision.Engine.Services.POI
{
    /// <summary>Owns one RAW snapshot. Small measurements never allocate full XYZ planes.</summary>
    internal sealed partial class RawColorMeasurementSource : IDisposable
    {
        private readonly object sync = new();
        private readonly RawColorTransformV1 transform;
        private byte[]? raw;
        private byte[]? xyz;
        private PoiMeasurementBuffer? xyzBuffer;
        private long visitedPixels;
        internal int Width { get; }
        internal int Height { get; }
        internal int Bpp { get; }
        internal int Channels => transform.Channels;
        internal bool IsPlanarRgb => Channels == 3 && transform.InterleavedBgr == 0;
        internal long CachedXyzBytes { get { lock (sync) return xyz?.LongLength ?? 0; } }

        internal T BorrowRaw<T>(Func<CVCIEFile, T> action)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                using CVCIEFile file = new() { Cols = Width, Rows = Height, Bpp = Bpp, Channels = Channels, FileExtType = CVType.Raw, Data = GetRaw() };
                // Keep disposal waiting until the layer has finished reading the reusable RAW pixels.
                return action(file);
            }
        }

        internal void UseCalculatedXyz(byte[] data)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                if (data.LongLength != checked((long)Width * Height * Channels * sizeof(float))) throw new ArgumentException("XYZ 布局不匹配。", nameof(data));
                xyzBuffer?.Dispose();
                xyz = data;
                xyzBuffer = new PoiMeasurementBuffer(data, Width, Height, 32, Channels);
            }
        }

        internal RawColorMeasurementSource(CVCIEFile file, ColorCalibrationSnapshot snapshot) : this(snapshot)
        {
            if (file.Cols != snapshot.Width || file.Rows != snapshot.Height
                || file.Bpp != snapshot.RawBpp || file.Channels != snapshot.Channels
                || file.Data == null || file.Data.LongLength != checked((long)file.Cols * file.Rows * file.Channels * (file.Bpp / 8)))
                throw new InvalidDataException("当前 RAW 像素不能直接重放此色度校正。");
            raw = file.Data;
        }

        private RawColorMeasurementSource(ColorCalibrationSnapshot snapshot)
        {
            snapshot.Validate();
            if (!snapshot.CanReplay) throw new InvalidDataException("当前 RAW 像素不能直接重放此色度校正。");
            Width = snapshot.Width; Height = snapshot.Height; Bpp = snapshot.RawBpp;
            transform = snapshot.ToNative();
        }

        internal bool TryGetCachedChannel(int channel, out ReadOnlyMemory<byte> samples)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                if (channel < 0 || channel >= Channels) throw new ArgumentOutOfRangeException(nameof(channel));
                if (xyz == null)
                {
                    samples = default;
                    return false;
                }

                int length = checked(Width * Height * sizeof(float));
                // The snapshot is read-only. A view retains its backing array if the cache is replaced.
                samples = xyz.AsMemory(checked(channel * length), length);
                return true;
            }
        }

        internal byte[] CreateChannel(int channel, CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                if (channel < 0 || channel >= Channels) throw new ArgumentOutOfRangeException(nameof(channel));
                byte[] output = GC.AllocateUninitializedArray<byte>(checked(Width * Height * sizeof(float)));
                FillChannel(channel, output, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return output;
            }
        }

        internal void CopyChannelTo(int channel, Span<float> destination)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                if (channel < 0 || channel >= Channels) throw new ArgumentOutOfRangeException(nameof(channel));
                if (destination.Length != checked(Width * Height))
                    throw new ArgumentException("XYZ 通道缓冲区尺寸与 RAW 图像不匹配。", nameof(destination));
                FillChannel(channel, MemoryMarshal.AsBytes(destination), CancellationToken.None);
            }
        }

        private void FillChannel(int channel, Span<byte> output, CancellationToken cancellationToken)
        {
            if (xyz != null)
                xyz.AsSpan(checked(channel * output.Length), output.Length).CopyTo(output);
            else
                TransformInto(Width, Height, GetRaw(cancellationToken), channel, MemoryMarshal.Cast<byte, float>(output));
        }

        internal void ReadXyzChunk(int start, Span<float> destination, CancellationToken token)
        {
            if (Channels != 3) throw new InvalidOperationException("RAW 真彩显示需要三通道色度校正。");
            int count = destination.Length / 3;
            if (count == 0 || destination.Length != count * 3)
                throw new ArgumentException("XYZ 数据块必须包含等长的三个平面。", nameof(destination));
            int pixelCount = checked(Width * Height);
            if (start < 0 || start > pixelCount - count) throw new ArgumentOutOfRangeException(nameof(start));

            token.ThrowIfCancellationRequested();
            lock (sync)
            {
                token.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                if (xyz != null)
                {
                    ReadOnlySpan<float> planes = MemoryMarshal.Cast<byte, float>(xyz.AsSpan());
                    for (int channel = 0; channel < 3; channel++)
                        planes.Slice(channel * pixelCount + start, count).CopyTo(destination.Slice(channel * count, count));
                }
                else
                {
                    // The opener may reuse the RAW array after this source is disposed.
                    ReadOnlySpan<byte> pixels = GetRaw(token);
                    int bytesPerSample = Bpp / 8;
                    if (transform.InterleavedBgr != 0)
                    {
                        TransformInto(count, 1, pixels.Slice(start * 3 * bytesPerSample, count * 3 * bytesPerSample), -1, destination);
                    }
                    else
                    {
                        int planeBytes = count * bytesPerSample;
                        byte[] rented = ArrayPool<byte>.Shared.Rent(planeBytes * 3);
                        try
                        {
                            Span<byte> block = rented.AsSpan(0, planeBytes * 3);
                            for (int channel = 0; channel < 3; channel++)
                                pixels.Slice((channel * pixelCount + start) * bytesPerSample, planeBytes).CopyTo(block.Slice(channel * planeBytes, planeBytes));
                            TransformInto(count, 1, block, -1, destination);
                        }
                        finally { ArrayPool<byte>.Shared.Return(rented); }
                    }
                }
            }
            token.ThrowIfCancellationRequested();
        }

        internal PoiMeasurementResult[] Calculate(IReadOnlyList<PoiMeasurementPoint> points, bool preserveNonPositiveValues,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(points);
            lock (sync)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                if (points.Count == 0) return Array.Empty<PoiMeasurementResult>();
                long visits = 0;
                foreach (PoiMeasurementPoint point in points)
                {
                    if (point.X < 0 || point.X >= Width || point.Y < 0 || point.Y >= Height || point.Width <= 0 || point.Height <= 0
                        || point.Shape is < PoiMeasurementShape.Point or > PoiMeasurementShape.Ellipse)
                        throw new ArgumentOutOfRangeException(nameof(points), "POI 坐标或尺寸无效。");
                    visits = Math.Min((long)Width * Height, visits + (point.Shape == PoiMeasurementShape.Point ? 1
                        : (long)Math.Min(Width, point.Width) * Math.Min(Height, point.Height)));
                }
                ConsiderFullBuffer(visits, cancellationToken);
                if (xyzBuffer != null) return preserveNonPositiveValues
                    ? PoiMeasurementService.CalculateRaw(xyzBuffer, points) : PoiMeasurementService.Calculate(xyzBuffer, points);
                if (points.Any(point => point.Shape == PoiMeasurementShape.Ellipse))
                {
                    var mixed = new PoiMeasurementResult[points.Count];
                    for (int i = 0; i < points.Count; i++)
                    {
                        PoiMeasurementPoint point = points[i];
                        mixed[i] = point.Shape == PoiMeasurementShape.Ellipse
                            ? CalculateRegion(ClosedPixelRegion.Ellipse(new System.Windows.Point(point.X, point.Y), point.Width / 2.0, point.Height / 2.0), preserveNonPositiveValues, cancellationToken)
                            : Calculate(new[] { point }, preserveNonPositiveValues, cancellationToken)[0];
                    }
                    return mixed;
                }
                if (bitmap != null && TryCalculateBitmapPoints(points, preserveNonPositiveValues, cancellationToken, out var sparse))
                    return sparse;

                byte[] samples = GetRaw(cancellationToken);
                PoiRequestV1[] requests = points.Select(point => new PoiRequestV1
                {
                    Type = (int)point.Shape, X = point.X, Y = point.Y,
                    Width = point.Shape == PoiMeasurementShape.Point ? 1 : point.Width,
                    Height = point.Shape == PoiMeasurementShape.Point ? 1 : point.Height,
                }).ToArray();
                PoiResultV1[] results = new PoiResultV1[requests.Length];
                PoiOptionsV2 options = Options(preserveNonPositiveValues);
                unsafe
                {
                    fixed (byte* pointer = samples)
                        Check(OpenCVMediaHelper.M_CalculateRawPoiBatchV1(Width, Height, Bpp, (IntPtr)pointer, (ulong)samples.LongLength,
                            in transform, requests, (uint)requests.Length, in options, results));
                }
                return results.Select(Convert).ToArray();
            }
        }

        internal PoiMeasurementResult CalculateRegion(ClosedPixelRegion region, bool preserveNonPositiveValues,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(region);
            lock (sync)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                RawPixelRunV1[] runs = region.GetRuns(Width, Height).Select(run => new RawPixelRunV1 { Y = run.Y, StartX = run.StartX, EndX = run.EndX }).ToArray();
                if (runs.Length == 0) throw new ArgumentException("该封闭区域内没有可测量的图像像素。");
                ConsiderFullBuffer(runs.Sum(run => (long)run.EndX - run.StartX), cancellationToken);
                if (xyzBuffer != null) return PoiMeasurementService.CalculateRegion(xyzBuffer, region, preserveNonPositiveValues);
                if (bitmap != null && TryCalculateBitmapRegion(runs, preserveNonPositiveValues, cancellationToken, out var sparse))
                    return sparse;
                return CalculateRegionFromRaw(GetRaw(cancellationToken), Width, Height, runs, preserveNonPositiveValues);
            }
        }

        internal T BorrowXyz<T>(Func<IntPtr, long, T> action)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                EnsureFullBuffer();
                return xyzBuffer!.Borrow(action);
            }
        }

        private void ConsiderFullBuffer(long visits, CancellationToken cancellationToken)
        {
            long pixels = (long)Width * Height;
            visitedPixels = Math.Min(pixels, visitedPixels + visits);
            long bytes = pixels * Channels * sizeof(float);
            // A bounded optional cache: large/repeated exact scans can amortize full conversion.
            // Low-memory machines keep the slower on-demand path instead of forcing a huge allocation.
            long budget = Math.Min(1024L * 1024 * 1024, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8);
            if (xyz == null && visitedPixels >= (pixels + 1) / 2 && bytes <= budget && bytes <= Array.MaxLength)
                EnsureFullBuffer(cancellationToken);
        }

        private void EnsureFullBuffer(CancellationToken cancellationToken = default)
        {
            if (xyz != null) return;
            byte[] rawPixels = GetRaw(cancellationToken);
            byte[] output = GC.AllocateUninitializedArray<byte>(checked(Width * Height * Channels * sizeof(float)));
            TransformInto(Width, Height, rawPixels, -1, MemoryMarshal.Cast<byte, float>(output.AsSpan()));
            cancellationToken.ThrowIfCancellationRequested();
            xyzBuffer = new PoiMeasurementBuffer(output, Width, Height, 32, Channels);
            xyz = output;
        }

        private unsafe void TransformInto(int width, int height, ReadOnlySpan<byte> pixels, int channel, Span<float> output)
        {
            fixed (byte* input = pixels)
            fixed (float* destination = output)
                Check(OpenCVMediaHelper.M_TransformRawColorV1(width, height, Bpp, (IntPtr)input, (ulong)pixels.Length,
                    in transform, channel, (IntPtr)destination, (ulong)output.Length));
        }

        private static PoiOptionsV2 Options(bool preserve)
        {
            PoiOptionsV2 options = PoiOptionsV2.Create();
            if (preserve) options.Flags = PoiOptionsFlagsV2.PreserveNonPositiveValues;
            return options;
        }
        private static PoiMeasurementResult Convert(PoiResultV1 result)
            => new(result.X, result.Y, result.Z, result.ChromaX, result.ChromaY, result.u, result.v, result.Cct, result.Wave);
        private static void Check(int result)
        {
            if (result != OpenCVCalibration.PoiOk) throw new InvalidOperationException($"RAW 色度计算失败：{result}。");
        }
        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(raw == null && bitmap == null, this);
        public void Dispose()
        {
            lock (sync) { raw = null; bitmap = null; xyz = null; xyzBuffer?.Dispose(); xyzBuffer = null; }
        }
    }
}
