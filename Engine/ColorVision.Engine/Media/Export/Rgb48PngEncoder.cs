using OpenCvSharp;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Media;

/// <summary>Streams the automatic 16-bit color PNG representation from an immutable image.</summary>
internal static class Rgb48PngEncoder
{
    private const int BytesPerPixel = 6;
    private const int IdatChunkSize = 256 * 1024;
    private static readonly uint[] CrcTable = CreateCrcTable();

    internal static void Write(string path, Mat source)
    {
        try { WriteCore(path, source.Cols, source.Rows, source.Data, source.Step(), null, null); }
        finally { GC.KeepAlive(source); }
    }

    internal static string? WriteRgb48(string path, BitmapSource source, bool bindPixels)
    {
        using IncrementalHash? hash = bindPixels ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        WriteCore(path, source.PixelWidth, source.PixelHeight, 0, 0, source, hash);
        return hash == null ? null : Convert.ToHexString(hash.GetHashAndReset());
    }

    private static unsafe void WriteCore(string path, int width, int height, nint pixels, long stride, BitmapSource? rgb, IncrementalHash? hash)
    {
        int rowBytes = checked(width * BytesPerPixel);
        int filteredStride = checked(rowBytes + 1);
        int batchRows = Math.Max(1, Math.Min(16, (1024 * 1024) / filteredStride));

        using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 16;
        header[9] = 2; // RGB
        WriteChunk(output, "IHDR"u8, header);

        ArrayPool<byte> pool = ArrayPool<byte>.Shared;
        byte[] rows = pool.Rent(batchRows * filteredStride);
        byte[]? idatBuffer = null;
        byte[]? rgbBuffer = null;
        try
        {
            idatBuffer = pool.Rent(IdatChunkSize);
            using IdatStream idat = new(output, idatBuffer);
            rgbBuffer = rgb != null ? pool.Rent(batchRows * rowBytes) : null;
            // Match OpenCV's automatic PNG policy while combining channel order, byte order and Sub filtering.
            ZLibCompressionOptions options = new() { CompressionLevel = 1, CompressionStrategy = ZLibCompressionStrategy.RunLengthEncoding };
            using (ZLibStream zlib = new(idat, options, leaveOpen: true))
            {
                for (int top = 0; top < height;)
                {
                    int count = Math.Min(batchRows, height - top);
                    if (rgbBuffer != null)
                    {
                        rgb!.CopyPixels(new Int32Rect(0, top, width, count), rgbBuffer, rowBytes, 0);
                        hash?.AppendData(rgbBuffer.AsSpan(0, count * rowBytes));
                    }

                    fixed (byte* buffer = rows)
                    fixed (byte* copied = rgbBuffer)
                    {
                        for (int row = 0; row < count; row++)
                        {
                            byte* filtered = buffer + row * filteredStride;
                            filtered[0] = 1; // Sub
                            byte* input = copied == null ? (byte*)(pixels + (top + row) * stride) : copied + row * rowBytes;
                            FilterRow(input, filtered + 1, rowBytes, rgb != null);
                        }
                    }
                    zlib.Write(rows.AsSpan(0, count * filteredStride));
                    top += count;
                }
            }
            idat.CompleteChunk();
        }
        finally
        {
            pool.Return(rows, clearArray: true);
            if (rgbBuffer != null) pool.Return(rgbBuffer, clearArray: true);
            if (idatBuffer != null) pool.Return(idatBuffer, clearArray: true);
        }
        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    private static unsafe void FilterRow(byte* source, byte* output, int length, bool sourceIsRgb)
    {
        int offset = 0;
        for (int channel = 0; channel < BytesPerPixel; channel++)
            output[channel] = source[sourceIsRgb ? (channel ^ 1) : BytesPerPixel - 1 - channel];
        offset += BytesPerPixel;

        Vector128<byte> bigEndianRgb = sourceIsRgb
            ? Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 128, 128, 128, 128)
            : Vector128.Create((byte)5, 4, 3, 2, 1, 0, 11, 10, 9, 8, 7, 6, 128, 128, 128, 128);
        // A vector writes two RGB pixels. The next iteration or scalar tail overwrites the last four lanes.
        for (; offset <= length - 16; offset += 2 * BytesPerPixel)
        {
            Vector128<byte> value = Sse2.LoadVector128(source + offset);
            Vector128<byte> left = Sse2.LoadVector128(source + offset - BytesPerPixel);
            Sse2.Store(output + offset, Ssse3.Shuffle(Sse2.Subtract(value, left), bigEndianRgb));
        }

        for (; offset < length; offset += BytesPerPixel)
        {
            for (int channel = 0; channel < BytesPerPixel; channel++)
            {
                int index = offset + (sourceIsRgb ? (channel ^ 1) : BytesPerPixel - 1 - channel);
                output[offset + channel] = unchecked((byte)(source[index] - source[index - BytesPerPixel]));
            }
        }
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(value, data.Length);
        output.Write(value);
        output.Write(type);
        output.Write(data);

        uint crc = uint.MaxValue;
        foreach (byte b in type)
            crc = (crc >> 8) ^ CrcTable[(crc ^ b) & 255];
        // Independent lookups for each eight-byte block avoid a per-byte dependency on the previous CRC.
        int index = 0;
        for (; index + 8 <= data.Length; index += 8)
        {
            ulong block = BinaryPrimitives.ReadUInt64LittleEndian(data[index..]) ^ crc;
            crc = CrcTable[7 * 256 + (byte)block] ^ CrcTable[6 * 256 + (byte)(block >> 8)]
                ^ CrcTable[5 * 256 + (byte)(block >> 16)] ^ CrcTable[4 * 256 + (byte)(block >> 24)]
                ^ CrcTable[3 * 256 + (byte)(block >> 32)] ^ CrcTable[2 * 256 + (byte)(block >> 40)]
                ^ CrcTable[1 * 256 + (byte)(block >> 48)] ^ CrcTable[(byte)(block >> 56)];
        }
        foreach (byte b in data[index..])
            crc = (crc >> 8) ^ CrcTable[(crc ^ b) & 255];
        BinaryPrimitives.WriteUInt32BigEndian(value, ~crc);
        output.Write(value);
    }

    private static uint[] CreateCrcTable()
    {
        uint[] table = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
            table[i] = crc;
        }
        for (int slice = 1; slice < 8; slice++)
        {
            for (int i = 0; i < 256; i++)
            {
                uint previous = table[(slice - 1) * 256 + i];
                table[slice * 256 + i] = (previous >> 8) ^ table[previous & 255];
            }
        }
        return table;
    }

    private sealed class IdatStream(Stream output, byte[] buffer) : Stream
    {
        private int used;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] source, int offset, int count) => Write(source.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> source)
        {
            while (!source.IsEmpty)
            {
                int count = Math.Min(source.Length, IdatChunkSize - used);
                source[..count].CopyTo(buffer.AsSpan(used));
                used += count;
                source = source[count..];
                if (used == IdatChunkSize)
                    CompleteChunk();
            }
        }

        internal void CompleteChunk()
        {
            if (used == 0)
                return;
            WriteChunk(output, "IDAT"u8, buffer.AsSpan(0, used));
            used = 0;
        }

        public override void Flush() { }
        public override int Read(byte[] destination, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
