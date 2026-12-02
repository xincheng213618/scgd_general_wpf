using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ColorVision.Database
{
    /// <summary>
    /// Strict UTF-8/GZip codec used by SQLite payload columns.
    /// Null and empty strings remain distinct, and decompression is bounded.
    /// </summary>
    public static class GzipTextPayloadCodec
    {
        public const int DefaultMaximumUtf8Bytes = 64 * 1024 * 1024;
        private const int Utf8BufferSize = 64 * 1024;
        private const int MaximumPooledDecodeBytes = 1024 * 1024;
        private const int StackUtf8BufferSize = 1024;
        private const int MaximumUtf8BytesPerChar = 3;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        public static GzipTextPayload Encode(string? text)
        {
            if (text == null)
                return new GzipTextPayload(null, null);

            int utf8Length;
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                utf8Length = WriteUtf8(gzip, text);
            return new GzipTextPayload(output.ToArray(), utf8Length);
        }

        private static int WriteUtf8(GZipStream gzip, string text)
        {
            if (text.Length <= Utf8BufferSize / MaximumUtf8BytesPerChar)
            {
                int capacity = text.Length * MaximumUtf8BytesPerChar;
                byte[]? rented = null;
                Span<byte> utf8 = capacity <= StackUtf8BufferSize
                    ? stackalloc byte[capacity]
                    : (rented = ArrayPool<byte>.Shared.Rent(capacity));
                try
                {
                    int length = StrictUtf8.GetBytes(text.AsSpan(), utf8);
                    gzip.Write(utf8[..length]);
                    return length;
                }
                finally
                {
                    if (rented != null)
                        ArrayPool<byte>.Shared.Return(rented, clearArray: true);
                }
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(Utf8BufferSize);
            try
            {
                Encoder encoder = StrictUtf8.GetEncoder();
                ReadOnlySpan<char> remaining = text.AsSpan();
                int utf8Length = 0;
                bool completed;
                do
                {
                    encoder.Convert(remaining, buffer.AsSpan(0, Utf8BufferSize), flush: true,
                        out int charsUsed, out int bytesUsed, out completed);
                    gzip.Write(buffer.AsSpan(0, bytesUsed));
                    remaining = remaining[charsUsed..];
                    utf8Length = checked(utf8Length + bytesUsed);
                }
                while (!completed);
                return utf8Length;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public static string? Decode(
            byte[]? compressedBytes,
            int? expectedUtf8Length,
            int maximumUtf8Bytes = DefaultMaximumUtf8Bytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumUtf8Bytes);

            if (compressedBytes == null)
            {
                if (expectedUtf8Length != null)
                    throw new InvalidDataException("压缩载荷为空，但记录的 UTF-8 长度不为空。");
                return null;
            }

            if (expectedUtf8Length is < 0)
                throw new InvalidDataException("压缩载荷记录了无效的 UTF-8 长度。");
            if (expectedUtf8Length > maximumUtf8Bytes)
                throw new InvalidDataException($"压缩载荷声明的长度超过允许上限 {maximumUtf8Bytes:N0} 字节。");

            try
            {
                using var input = new MemoryStream(compressedBytes, writable: false);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                if (expectedUtf8Length is int expected)
                    return DecodeKnownLength(gzip, expected, maximumUtf8Bytes);

                using var output = new MemoryStream();
                byte[] buffer = ArrayPool<byte>.Shared.Rent(Utf8BufferSize);
                try
                {
                    int read;
                    while ((read = gzip.Read(buffer, 0, Utf8BufferSize)) != 0)
                    {
                        if (output.Length + read > maximumUtf8Bytes)
                            throw new InvalidDataException($"解压后的载荷超过允许上限 {maximumUtf8Bytes:N0} 字节。");
                        output.Write(buffer, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                int utf8Length = checked((int)output.Length);
                return StrictUtf8.GetString(output.GetBuffer(), 0, utf8Length);
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or DecoderFallbackException)
            {
                throw new InvalidDataException("GZip 文本载荷损坏或不是有效的 UTF-8。", ex);
            }
        }

        private static string DecodeKnownLength(GZipStream gzip, int expected, int maximumUtf8Bytes)
        {
            if (expected <= StackUtf8BufferSize)
                return DecodeIntoBuffer(gzip, stackalloc byte[expected], maximumUtf8Bytes);
            if (expected > MaximumPooledDecodeBytes)
                return DecodeIntoBuffer(gzip, GC.AllocateUninitializedArray<byte>(expected), maximumUtf8Bytes);

            byte[] rented = ArrayPool<byte>.Shared.Rent(expected);
            try
            {
                return DecodeIntoBuffer(gzip, rented.AsSpan(0, expected), maximumUtf8Bytes);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }

        private static string DecodeIntoBuffer(GZipStream gzip, Span<byte> output, int maximumUtf8Bytes)
        {
            int length = 0;
            while (length < output.Length)
            {
                int read = gzip.Read(output[length..]);
                if (read == 0) break;
                length += read;
            }

            // Read through the GZip trailer. Count any undeclared bytes before reporting a length mismatch.
            if (length == output.Length && gzip.Read(stackalloc byte[1]) != 0)
                length = ReadExcessLength(gzip, length, maximumUtf8Bytes);

            if (length != output.Length)
                throw new InvalidDataException(
                    $"解压后的 UTF-8 长度不一致，期望 {output.Length:N0}，实际 {length:N0} 字节。");
            return StrictUtf8.GetString(output);
        }

        private static int ReadExcessLength(GZipStream gzip, int length, int maximumUtf8Bytes)
        {
            if (length == maximumUtf8Bytes)
                throw new InvalidDataException($"解压后的载荷超过允许上限 {maximumUtf8Bytes:N0} 字节。");

            length++;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Utf8BufferSize);
            try
            {
                int read;
                while ((read = gzip.Read(buffer, 0, Utf8BufferSize)) != 0)
                {
                    if (read > maximumUtf8Bytes - length)
                        throw new InvalidDataException($"解压后的载荷超过允许上限 {maximumUtf8Bytes:N0} 字节。");
                    length += read;
                }
                return length;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public static string? CreatePreview(string? text, int maximumCharacters = 256)
        {
            if (text == null)
                return null;
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCharacters);
            if (text.Length <= maximumCharacters)
                return text;

            int length = maximumCharacters;
            if (length > 0 && char.IsHighSurrogate(text[length - 1]))
                length--;
            return string.Concat(text.AsSpan(0, length), "…");
        }
    }

    public readonly record struct GzipTextPayload(byte[]? CompressedBytes, int? Utf8Length);
}
