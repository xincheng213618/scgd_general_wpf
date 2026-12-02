using ColorVision.Core;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.POI;
using ColorVision.FileIO;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace ColorVision.Engine.Media;

/// <summary>Reads original RAW and replays calibration only at the sampled pixels.</summary>
internal sealed class CvRawProfileSource : IBatchedImageProfileMeasurementSource
{
    private const int TransformBlockPixels = 1024;
    private readonly Stream? _stream;
    private readonly RawColorMeasurementSource? _rawSource;
    private readonly Action? _checkContent;
    private readonly byte[]? _cachedPixels;
    private readonly MemoryMappedFile? _mapping;
    private readonly MemoryMappedViewAccessor? _view;
    private readonly long _payloadStart;
    private readonly int _retainedPayloadLength;
    private readonly int _bpp;
    private readonly int _channels;
    private readonly bool _interleaved;
    private readonly RawColorTransformV1? _transform;
    private readonly CancellationToken _token;
    // Bilinear sampling revisits the same four neighbours for each channel.
    private readonly (long Pixel, float[] Values)[] _cache = new (long, float[])[4];
    private int _cacheIndex;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public int RawChannelCount => _channels * (_transform.HasValue ? 2 : 1);
    public IReadOnlyList<string> ChannelNames { get; }
    public string FormatName => $"{(_rawSource == null ? "CVRAW" : "Decoded RAW")} {_bpp}-bit; original pixels";
    public string ValueDescription => _transform.HasValue
        ? "RGB/Gray in DN; calibrated XYZ matches native float output before interpolation; x/y is computed after XYZ interpolation. No normalization or clamping."
        : "Original RAW pixels in DN; no normalization or clamping.";
    public string? GetUnit(int channel) => ChannelNames[channel] switch { "CIE x" or "CIE y" => "1", "CIE X" or "CIE Y" or "CIE Z" => null, _ => "DN" };

    internal static IReadOnlyList<ImageProfileSourceOption> CreateOptions(string path)
    {
        // Displaying cached pixels must not depend on the profile tool's disk mapping.
        if (CVFileReadCache.GetCachedLength(path).HasValue)
            return [new("原始图像 / CIE 全部通道", token => new CvRawProfileSource(path, true, token))];
        FileInfo identity = new(path);
        long length = identity.Length;
        DateTime modified = identity.LastWriteTimeUtc;
        return [new("原始图像 / CIE 全部通道", token =>
        {
            var source = new CvRawProfileSource(path, true, token);
            try
            {
                FileInfo current = new(path);
                if (current.Length == length && current.LastWriteTimeUtc == modified) return source;
                throw new IOException("CVRAW 文件已改变，请重新打开图像后分析。");
            }
            catch { source.Dispose(); throw; }
        })];
    }

    internal CvRawProfileSource(string path, bool calibrated, CancellationToken token = default)
        : this(path, calibrated, token, verifiedSource: null) { }

    internal CvRawProfileSource(FileStream verifiedSource, CancellationToken token)
        : this(verifiedSource.Name, calibrated: false, token, verifiedSource) { }

    private CvRawProfileSource(string path, bool calibrated, CancellationToken token, FileStream? verifiedSource)
    {
        if (verifiedSource == null) token.ThrowIfCancellationRequested();
        _stream = verifiedSource ?? CVFileReadCache.OpenRetainedRead(path);
        try
        {
            token.ThrowIfCancellationRequested();
            int headerEnd = CVFileUtil.ReadCIEFileHeader(_stream, out CVCIEFile header, maximumChannels: 3);
            using (header)
            {
                bool isRaw = string.Equals(Path.GetExtension(path), ".cvraw", StringComparison.OrdinalIgnoreCase);
                if (headerEnd <= 0 || !isRaw || header.Version is < 1 or > 3
                    || header.Rows <= 0 || header.Cols <= 0 || header.Channels is not (1 or 3) || header.Bpp is not (8 or 16))
                    throw new InvalidDataException("CVRAW 剖面数据头无效。");
                header.FileExtType = CVType.Raw;
                Width = header.Cols; Height = header.Rows; _bpp = header.Bpp; _channels = header.Channels;
                ColorCalibrationSnapshot? snapshot = calibrated ? ColorCalibrationSnapshot.Read(CVFileMetadata.ReadFromStream(_stream), header) : null;
                if (calibrated && snapshot?.CanReplay != true) throw new InvalidDataException("CVRAW 没有可重放的色度校正参数。");
                _interleaved = snapshot?.InterleavedBgr ?? true;
                _transform = snapshot?.ToNative();
                string[] rawNames = _channels == 1 ? ["Gray"] : calibrated ? ["B", "G", "R"] : ["B", "G", "R", "Luminance"];
                ChannelNames = Array.AsReadOnly(!calibrated ? rawNames : rawNames.Concat(_channels == 1
                    ? new[] { "CIE Y" } : new[] { "CIE X", "CIE Y", "CIE Z", "CIE x", "CIE y" }).ToArray());
                _stream.Position = headerEnd;
                using var reader = new BinaryReader(_stream, System.Text.Encoding.UTF8, leaveOpen: true);
                long bytes = header.Version == 2 ? reader.ReadInt64() : reader.ReadInt32();
                _payloadStart = _stream.Position;
                if (bytes < checked((long)Width * Height * _channels * (_bpp / 8)) || bytes > _stream.Length - _payloadStart)
                    throw new InvalidDataException("CVRAW 像素数据不完整。");
            }
            token.ThrowIfCancellationRequested();
            if (_stream is FileStream file)
            {
                _mapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
                try { _view = _mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read); }
                catch { _mapping.Dispose(); throw; }
            }
            else
            {
                int length = checked(Width * Height * _channels * (_bpp / 8));
                // Keep the snapshot, so even a sparse profile can read it without copying the frame.
                if (CVFileReadCache.TryUseCachedRange(_stream, _payloadStart, length, static _ => { }))
                    _retainedPayloadLength = length;
                else
                {
                    _cachedPixels = GC.AllocateUninitializedArray<byte>(length);
                    _stream.ReadExactly(_cachedPixels);
                    _stream.Dispose();
                }
            }
            _token = token;
        }
        catch { _stream.Dispose(); throw; }
    }

    internal CvRawProfileSource(RawColorMeasurementSource source, ColorCalibrationSnapshot snapshot, CancellationToken token, Action checkContent)
    {
        token.ThrowIfCancellationRequested();
        checkContent();
        // Borrow for each read instead of retaining a pixel array after document retirement.
        source.CheckActive();
        _rawSource = source;
        _checkContent = checkContent;
        Width = source.Width; Height = source.Height; _bpp = source.Bpp; _channels = source.Channels;
        _interleaved = snapshot.InterleavedBgr;
        _transform = snapshot.ToNative();
        _token = token;
        ChannelNames = Array.AsReadOnly(_channels == 1 ? new[] { "Gray", "CIE Y" }
            : new[] { "B", "G", "R", "CIE X", "CIE Y", "CIE Z", "CIE x", "CIE y" });
    }

    public double GetChannelValue(int channel, ReadOnlySpan<double> values)
    {
        if (_channels == 1) return values[channel];
        if (!_transform.HasValue) return channel < 3 ? values[channel] : 0.114 * values[0] + 0.587 * values[1] + 0.299 * values[2];
        return channel switch
        {
            < 6 => values[channel],
            _ => CvcieProfileSource.Chromaticity(values[3], values[4], values[5], channel == 6 ? 0 : 1),
        };
    }

    public double Read(int x, int y, int channel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _token.ThrowIfCancellationRequested();
        _checkContent?.Invoke();
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height || (uint)channel >= (uint)RawChannelCount)
            throw new ArgumentOutOfRangeException(nameof(x));
        // Validate the owner even on a cache hit. Old requests cannot keep reading retired pixels.
        if (_rawSource?.HasDeferredBitmap == true)
        {
            Span<ushort> bgr = stackalloc ushort[3];
            if (_rawSource.TryReadBitmapBgr48([(x, y)], bgr, _token))
            {
                double sample = ReadCore(x, y, channel, default, bgr);
                _token.ThrowIfCancellationRequested();
                _checkContent?.Invoke();
                return sample;
            }
        }
        if (_rawSource != null) return _rawSource.BorrowRaw(file => ReadCore(x, y, channel, file.Data));
        if (_retainedPayloadLength == 0) return ReadCore(x, y, channel, _cachedPixels);

        double result = 0;
        UseRetainedPayload(raw => result = ReadCore(x, y, channel, raw));
        return result;
    }

    public void ReadPixels(ReadOnlyMemory<(int X, int Y)> pixels, Memory<double> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int channelCount = RawChannelCount;
        if (destination.Length < (long)pixels.Length * channelCount)
            throw new ArgumentException("The destination is too small for the profile pixels.", nameof(destination));

        for (int offset = 0; offset < pixels.Length;)
        {
            _token.ThrowIfCancellationRequested();
            _checkContent?.Invoke();
            int count = Math.Min(TransformBlockPixels, pixels.Length - offset);
            ReadOnlyMemory<(int X, int Y)> block = pixels.Slice(offset, count);
            Memory<double> target = destination.Slice(offset * channelCount, count * channelCount);
            if (_rawSource == null) ReadPixelBlock(block, target, _cachedPixels);
            else if (!TryReadBitmapBlock(block.Span, target.Span))
            {
                _rawSource.BorrowRaw(file =>
                {
                    ReadPixelBlock(block, target, file.Data);
                    return 0;
                });
            }
            offset += count;
        }
        _token.ThrowIfCancellationRequested();
        _checkContent?.Invoke();
    }

    private bool TryReadBitmapBlock(ReadOnlySpan<(int X, int Y)> pixels, Span<double> destination)
    {
        if (!_rawSource!.HasDeferredBitmap) return false;
        Span<ushort> bgr = stackalloc ushort[pixels.Length * 3];
        if (!_rawSource.TryReadBitmapBgr48(pixels, bgr, _token)) return false;
        int channelCount = RawChannelCount;
        for (int index = 0; index < pixels.Length; index++)
        {
            int offset = index * 3;
            int output = index * channelCount;
            destination[output] = bgr[offset];
            destination[output + 1] = bgr[offset + 1];
            destination[output + 2] = bgr[offset + 2];
        }
        WriteCalibratedBlock(MemoryMarshal.AsBytes(bgr), destination, pixels.Length);
        return true;
    }

    private void UseRetainedPayload(Action<ReadOnlySpan<byte>> read)
    {
        if (!CVFileReadCache.TryUseCachedRange(_stream!, _payloadStart, _retainedPayloadLength, read))
            throw new ObjectDisposedException(nameof(CvRawProfileSource));
    }

    private unsafe void ReadPixelBlock(ReadOnlyMemory<(int X, int Y)> pixels, Memory<double> destination, byte[]? buffer)
    {
        if (_retainedPayloadLength != 0)
        {
            UseRetainedPayload(raw =>
            {
                fixed (byte* source = raw) ReadPixelBlockCore(pixels.Span, destination.Span, source);
            });
            return;
        }
        if (buffer != null)
        {
            fixed (byte* source = buffer) ReadPixelBlockCore(pixels.Span, destination.Span, source);
            return;
        }

        // Hold one mapping reference for the block. The constructor validated the payload,
        // and ReadPixelBlockCore bounds-checks each requested coordinate before dereferencing.
        MemoryMappedViewAccessor view = _view!;
        long payloadOffset = view.PointerOffset + _payloadStart;
        var handle = view.SafeMemoryMappedViewHandle;
        byte* mapped = null;
        handle.AcquirePointer(ref mapped);
        try { ReadPixelBlockCore(pixels.Span, destination.Span, mapped + payloadOffset); }
        finally { handle.ReleasePointer(); }
    }

    private unsafe void ReadPixelBlockCore(ReadOnlySpan<(int X, int Y)> pixels, Span<double> destination, byte* source)
    {
        bool calibrated = _transform.HasValue;
        int bytesPerSample = _bpp / 8;
        int channelCount = RawChannelCount;
        bool planar = !_interleaved && _channels == 3;
        long planeSize = (long)Width * Height;
        long channelStride = planar ? -planeSize : 1;
        Span<byte> packed = calibrated ? stackalloc byte[pixels.Length * _channels * bytesPerSample] : Span<byte>.Empty;
        for (int index = 0; index < pixels.Length; index++)
        {
            var (x, y) = pixels[index];
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
                throw new ArgumentOutOfRangeException(nameof(pixels));
            long pixel = (long)y * Width + x;
            long sourceElement = planar ? 2 * planeSize + pixel : pixel * _channels;
            for (int channel = 0; channel < _channels; channel++, sourceElement += channelStride)
            {
                ushort value = bytesPerSample == 1 ? source[sourceElement]
                    : BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(source + sourceElement * sizeof(ushort), sizeof(ushort)));
                destination[index * channelCount + channel] = value;
                if (!calibrated) continue;
                int element = index * _channels + channel;
                if (bytesPerSample == 1) packed[element] = (byte)value;
                else BinaryPrimitives.WriteUInt16LittleEndian(packed.Slice(element * sizeof(ushort), sizeof(ushort)), value);
            }
        }
        if (!calibrated) return;

        WriteCalibratedBlock(packed, destination, pixels.Length);
    }

    private void WriteCalibratedBlock(ReadOnlySpan<byte> packed, Span<double> destination, int count)
    {
        // Each gathered row uses interleaved BGR (or Gray), independent of the source layout.
        // Native conversion still produces planar float XYZ before any profile interpolation.
        Span<float> xyz = stackalloc float[count * _channels];
        TransformRawSamples(packed, xyz, count, interleavedBgr: true);
        int channelCount = RawChannelCount;
        for (int index = 0; index < count; index++)
            for (int channel = 0; channel < _channels; channel++)
                destination[index * channelCount + _channels + channel] = xyz[channel * count + index];
    }

    private double ReadCore(int x, int y, int channel, ReadOnlySpan<byte> raw, ReadOnlySpan<ushort> bitmapBgr = default)
    {
        long pixel = (long)y * Width + x;
        if (channel < _channels) return bitmapBgr.IsEmpty ? ReadRaw(pixel, channel, raw) : bitmapBgr[channel];
        foreach (var cached in _cache)
            if (cached.Values != null && cached.Pixel == pixel) return cached.Values[channel - _channels];
        float[] values;
        if (bitmapBgr.IsEmpty) values = TransformPixel(pixel, raw);
        else
        {
            values = new float[_channels];
            TransformRawSamples(MemoryMarshal.AsBytes(bitmapBgr), values, 1, interleavedBgr: true);
        }
        _cache[_cacheIndex++ % _cache.Length] = (pixel, values);
        return values[channel - _channels];
    }

    private ushort ReadRaw(long pixel, int channel, ReadOnlySpan<byte> raw)
    {
        long element = _interleaved || _channels == 1 ? pixel * _channels + channel : (2 - channel) * (long)Width * Height + pixel;
        long offset = checked(element * (_bpp / 8));
        if (!raw.IsEmpty) return _bpp == 8 ? raw[checked((int)offset)] : BinaryPrimitives.ReadUInt16LittleEndian(raw[checked((int)offset)..]);
        offset += _payloadStart;
        return _bpp == 8 ? _view!.ReadByte(offset) : _view!.ReadUInt16(offset);
    }

    private float[] TransformPixel(long pixel, ReadOnlySpan<byte> source)
    {
        Span<byte> raw = stackalloc byte[_channels * (_bpp / 8)];
        for (int channel = 0; channel < _channels; channel++)
        {
            // A 1x1 planar RGB buffer and a 1x1 interleaved BGR buffer differ only in order.
            int inputChannel = _interleaved || _channels == 1 ? channel : 2 - channel;
            ushort value = ReadRaw(pixel, inputChannel, source);
            if (_bpp == 8) raw[channel] = (byte)value;
            else BinaryPrimitives.WriteUInt16LittleEndian(raw.Slice(channel * sizeof(ushort), sizeof(ushort)), value);
        }
        float[] values = new float[_channels];
        TransformRawSamples(raw, values, 1, _interleaved);
        return values;
    }

    private unsafe void TransformRawSamples(ReadOnlySpan<byte> raw, Span<float> values, int pixelCount, bool interleavedBgr)
    {
        RawColorTransformV1 transform = _transform!.Value;
        transform.InterleavedBgr = interleavedBgr ? 1 : 0;
        fixed (byte* input = raw)
        fixed (float* output = values)
        {
            int status = OpenCVMediaHelper.M_TransformRawColorV1(pixelCount, 1, _bpp, (IntPtr)input, (ulong)raw.Length,
                in transform, -1, (IntPtr)output, (ulong)values.Length);
            if (status != OpenCVCalibration.PoiOk) throw new InvalidOperationException($"RAW 色度计算失败：{status}。");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view?.Dispose(); _mapping?.Dispose(); _stream?.Dispose();
    }
}
