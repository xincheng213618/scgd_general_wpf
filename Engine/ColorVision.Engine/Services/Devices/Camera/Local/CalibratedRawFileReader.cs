using ColorVision.Core;
using ColorVision.FileIO;
using OpenCvSharp;
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

/// <summary>
/// Replays float channels from the saved color calibration using a mapped file or
/// a retained cache snapshot. Releasing the cache retires the snapshot while replay holds it.
/// </summary>
public sealed class CalibratedRawFileReader : IDisposable
{
    private static int nativeXzUnavailable;
    private readonly Stream stream;
    private readonly string filePath;
    private readonly byte[]? cachedPixels;
    private readonly MemoryMappedFile? mapping;
    private readonly MemoryMappedViewAccessor? view;
    private readonly ColorCalibrationSnapshot snapshot;
    private readonly RawColorTransformV1 transform;
    private readonly long payloadStart;
    private readonly long payloadBytes;
    private readonly object sync = new();
    private bool disposed;

    public int Width => snapshot.Width;
    public int Height => snapshot.Height;
    public int Channels => snapshot.Channels;

    /// <summary>Validates a calibrated CVRAW and returns its replayable channel count by reading its header and metadata.</summary>
    public static int ReadReplayableChannelCount(string filePath)
    {
        using Stream source = CVFileReadCache.OpenRead(filePath, populateCache: false);
        return ReadSource(source, filePath).Snapshot.Channels;
    }

    public CalibratedRawFileReader(string filePath)
    {
        this.filePath = filePath;
        stream = CVFileReadCache.OpenRetainedRead(filePath);
        try
        {
            (snapshot, payloadStart, payloadBytes) = ReadSource(stream, filePath);
            transform = snapshot.ToNative();
            if (stream is FileStream file)
            {
                mapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
                try { view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read); }
                catch { mapping.Dispose(); throw; }
            }
            else if (!CVFileReadCache.TryUseCachedRange(stream, payloadStart, checked((int)payloadBytes), static _ => { }))
            {
                cachedPixels = GC.AllocateUninitializedArray<byte>(checked((int)payloadBytes));
                stream.ReadExactly(cachedPixels);
                stream.Dispose();
            }
        }
        catch { stream.Dispose(); throw; }
    }

    private static (ColorCalibrationSnapshot Snapshot, long PayloadStart, long PayloadBytes) ReadSource(Stream source, string filePath)
    {
        int headerEnd = CVFileUtil.ReadCIEFileHeader(source, out CVCIEFile header, maximumChannels: 3);
        using (header)
        {
            if (headerEnd <= 0 || !string.Equals(Path.GetExtension(filePath), ".cvraw", StringComparison.OrdinalIgnoreCase) || header.Version is < 1 or > 3
                || header.Rows <= 0 || header.Cols <= 0 || header.Channels is not (1 or 3) || header.Bpp is not (8 or 16))
                throw new InvalidDataException("CVRAW 数据头无效或不受支持。");
            header.FileExtType = CVType.Raw;
            ColorCalibrationSnapshot calibration = ColorCalibrationSnapshot.Read(CVFileMetadata.ReadFromStream(source), header)
                ?? throw new InvalidDataException("CVRAW 没有色度校正参数。");
            if (!calibration.CanReplay) throw new InvalidDataException("CVRAW 的色度校正参数不适用于当前像素数据，无法重放。");
            if (checked((long)calibration.Width * calibration.Height * sizeof(float)) > Array.MaxLength)
                throw new InvalidDataException("CVRAW 校正通道过大。");
            source.Position = headerEnd;
            using var reader = new BinaryReader(source, System.Text.Encoding.UTF8, leaveOpen: true);
            long declaredBytes = header.Version == 2 ? reader.ReadInt64() : reader.ReadInt32();
            long start = source.Position;
            long length = checked((long)calibration.Width * calibration.Height * calibration.Channels * (calibration.RawBpp / 8));
            if (declaredBytes < length || declaredBytes > source.Length - start)
                throw new InvalidDataException("CVRAW 像素数据不完整。");
            return (calibration, start, length);
        }
    }

    /// <summary>Reads X/Y/Z by index 0/1/2; a monochrome calibration exposes only Y at index 0.</summary>
    public unsafe CVCIEFile ReadChannel(int channel, CancellationToken cancellationToken = default)
    {
        lock (sync)
        {
            ValidateChannelRequest(channel, cancellationToken);
            byte[] data = GC.AllocateUninitializedArray<byte>(checked(Width * Height * sizeof(float)));
            fixed (byte* output = data)
                TransformChannel(channel, (nint)output, cancellationToken);
            return new CVCIEFile
            {
                Version = 2, FileExtType = CVType.CIE, FilePath = filePath,
                Rows = Height, Cols = Width, Bpp = 32, Channels = Channels,
                Exp = (float[])snapshot.Exposure.Clone(), Data = data,
            };
        }
    }

    /// <summary>Replays one channel into an owned Float32 Mat. The caller disposes the Mat.</summary>
    public (Mat Pixels, float[] Exposure) ReadChannelMat(int channel, CancellationToken cancellationToken = default)
    {
        lock (sync)
        {
            ValidateChannelRequest(channel, cancellationToken);
            Mat? plane = new(Height, Width, MatType.CV_32FC1);
            try
            {
                TransformChannel(channel, ContiguousPlaneData(plane), cancellationToken);
                (Mat Pixels, float[] Exposure) result = (plane, (float[])snapshot.Exposure.Clone());
                plane = null;
                return result;
            }
            finally { plane?.Dispose(); }
        }
    }

    /// <summary>
    /// Replays X and Z into two owned Float32 Mats, or returns null if the native helper lacks paired replay.
    /// The caller disposes both Mats. Cancellation is checked before and after the native call.
    /// </summary>
    public (Mat X, Mat Z)? TryReadXzMats(CancellationToken cancellationToken = default)
    {
        lock (sync)
        {
            ValidateChannelRequest(2, cancellationToken);
            if (Volatile.Read(ref nativeXzUnavailable) != 0) return null;
            Mat? x = null, z = null;
            try
            {
                x = new Mat(Height, Width, MatType.CV_32FC1);
                z = new Mat(Height, Width, MatType.CV_32FC1);
                if (!TryTransformXz(ContiguousPlaneData(x), ContiguousPlaneData(z), cancellationToken)) return null;
                (Mat X, Mat Z) result = (x, z);
                x = null;
                z = null;
                return result;
            }
            finally
            {
                x?.Dispose();
                z?.Dispose();
            }
        }
    }

    private nint ContiguousPlaneData(Mat plane)
    {
        nint output = plane.Data;
        if (output == 0 || plane.Step() != (long)Width * sizeof(float))
            throw new InvalidOperationException("RAW 色度通道需要连续的 Float32 缓冲。");
        return output;
    }

    private void ValidateChannelRequest(int channel, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if ((uint)channel >= (uint)Channels) throw new ArgumentOutOfRangeException(nameof(channel));
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void TransformChannel(int channel, nint output, CancellationToken cancellationToken)
    {
        WithRawPayload(raw => CheckStatus(OpenCVMediaHelper.M_TransformRawColorV1(Width, Height, snapshot.RawBpp, raw,
            (ulong)payloadBytes, in transform, channel, output, (ulong)Width * (ulong)Height)));
        cancellationToken.ThrowIfCancellationRequested();
    }

    private bool TryTransformXz(nint x, nint z, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool available = true;
        try
        {
            WithRawPayload(raw => CheckStatus(OpenCVMediaHelper.M_TransformRawColorXZV1(Width, Height, snapshot.RawBpp, raw,
                (ulong)payloadBytes, in transform, x, z, (ulong)Width * (ulong)Height)));
        }
        catch (EntryPointNotFoundException)
        {
            Volatile.Write(ref nativeXzUnavailable, 1);
            available = false;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return available;
    }

    private unsafe void WithRawPayload(Action<nint> read)
    {
        if (view != null)
        {
            byte* raw = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref raw);
            try { read((nint)(raw + view.PointerOffset + payloadStart)); }
            finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
        }
        else if (cachedPixels != null)
        {
            fixed (byte* raw = cachedPixels) read((nint)raw);
        }
        else if (!CVFileReadCache.TryUseCachedRange(stream, payloadStart, (int)payloadBytes, bytes =>
        {
            fixed (byte* raw = bytes) read((nint)raw);
        }))
            throw new InvalidDataException("CVRAW 缓存像素数据不可用。");
    }

    private static void CheckStatus(int status)
    {
        if (status != OpenCVCalibration.PoiOk) throw new InvalidOperationException($"RAW 色度计算失败：{status}。");
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            view?.Dispose();
            mapping?.Dispose();
            stream.Dispose();
        }
    }
}
