using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.FileIO
{
    public readonly record struct CVFilePixelLayout(int Width, int Height, int BitsPerChannel, int Channels);

    /// <summary>A versioned, opaque parameter value. Unknown kinds and versions survive updates.</summary>
    public sealed class CVFileProperty
    {
        public uint Version { get; }
        public byte[] Value { get; }

        public CVFileProperty(uint version, byte[] value)
        {
            Version = version;
            Value = value == null ? throw new ArgumentNullException(nameof(value)) : (byte[])value.Clone();
        }
    }

    /// <summary>
    /// Optional current properties after the declared CVRAW/CVCIE pixel payload.
    /// Updating one kind replaces its value, preserves other kinds, and truncates the old tail.
    /// The pixel payload and existing container version are never rewritten.
    /// </summary>
    public static class CVFileMetadata
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("CVMD0001");
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private const int FooterLength = 64;
        public const int MaximumMetadataBytes = 64 * 1024 * 1024;

        public static IReadOnlyDictionary<string, CVFileProperty> Read(string filePath)
        {
            using (Stream stream = CVFileReadCache.OpenRead(filePath, populateCache: false))
                return ReadFromStream(stream);
        }

        /// <summary>Reads the metadata from an already-open image snapshot and preserves its position.</summary>
        public static IReadOnlyDictionary<string, CVFileProperty> ReadFromStream(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            long position = stream.Position;
            try
            {
                long pixelEnd = GetPixelRange(stream).End;
                return ReadProperties(stream, pixelEnd, false);
            }
            finally { stream.Position = position; }
        }

        public static void SetProperty(string filePath, string kind, uint version, byte[] value)
        {
            if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("Property kind is required.", nameof(kind));
            if (value == null) throw new ArgumentNullException(nameof(value));
            if (value.Length > MaximumMetadataBytes) throw new ArgumentOutOfRangeException(nameof(value));
            CVFileReadCache.UpdateMetadata(filePath, stream => SetPropertyCore(stream, kind, version, value));
        }

        private static CVFileReadCache.FileTail SetPropertyCore(Stream stream, string kind, uint version, byte[] value)
        {
            var (pixelStart, pixelEnd, _) = GetPixelRange(stream);
            Dictionary<string, CVFileProperty> properties = ReadProperties(stream, pixelEnd, true);
            properties[kind] = new CVFileProperty(version, value);
            return new CVFileReadCache.FileTail(pixelStart, pixelEnd, Serialize(properties, pixelEnd));
        }

        /// <summary>Replaces related records together in one validated tail update.</summary>
        public static void SetProperties(string filePath, IReadOnlyDictionary<string, CVFileProperty> updates)
        {
            if (updates == null) throw new ArgumentNullException(nameof(updates));
            var detached = new Dictionary<string, CVFileProperty>(StringComparer.Ordinal);
            foreach (var item in updates)
            {
                if (string.IsNullOrWhiteSpace(item.Key)) throw new ArgumentException("Property kind is required.", nameof(updates));
                if (item.Value == null || item.Value.Value.Length > MaximumMetadataBytes) throw new ArgumentException("Invalid metadata property.", nameof(updates));
                detached.Add(item.Key, new CVFileProperty(item.Value.Version, item.Value.Value));
            }
            UpdateProperties(filePath, (_, _) => detached);
        }

        /// <summary>Builds property updates from the target's validated pixel layout and current records under the file write lock.
        /// The callback must only compute and return replacement records.</summary>
        public static void UpdateProperties(string filePath,
            Func<CVFilePixelLayout, IReadOnlyDictionary<string, CVFileProperty>, IReadOnlyDictionary<string, CVFileProperty>> createUpdates)
        {
            ArgumentNullException.ThrowIfNull(createUpdates);
            CVFileReadCache.UpdateMetadata(filePath, stream =>
            {
                var (pixelStart, pixelEnd, layout) = GetPixelRange(stream);
                var properties = ReadProperties(stream, pixelEnd, true);
                foreach (var item in createUpdates(layout, properties)) properties[item.Key] = item.Value;
                return new CVFileReadCache.FileTail(pixelStart, pixelEnd, Serialize(properties, pixelEnd));
            });
        }

        internal static bool ReplaceTail(FileStream stream, CVFileReadCache.FileTail tail, Stream cached)
        {
            stream.Position = tail.Offset;
            byte[] previous = ReadExactly(stream, checked((int)(stream.Length - tail.Offset)));
            bool cacheMatches = cached != null && HasMatchingHeaderAndTail(stream, cached, tail, previous);
            try
            {
                WriteTail(stream, tail.Offset, tail.Bytes);
            }
            catch (Exception writeError)
            {
                // Preserve the existing best-effort rollback contract for reported IO errors.
                try { WriteTail(stream, tail.Offset, previous); }
                catch (Exception rollbackError) { throw new AggregateException("Metadata update and rollback failed; pixel data was not rewritten.", writeError, rollbackError); }
                throw;
            }
            return cacheMatches;
        }

        private static bool HasMatchingHeaderAndTail(FileStream disk, Stream cached, CVFileReadCache.FileTail tail, ReadOnlySpan<byte> previous)
        {
            if (cached.Length != disk.Length) return false;

            Span<byte> diskBytes = stackalloc byte[4096];
            Span<byte> cacheBytes = stackalloc byte[4096];
            disk.Position = cached.Position = 0;
            for (long remaining = tail.PixelStart; remaining > 0;)
            {
                int count = (int)Math.Min(diskBytes.Length, remaining);
                disk.ReadExactly(diskBytes[..count]);
                cached.ReadExactly(cacheBytes[..count]);
                if (!diskBytes[..count].SequenceEqual(cacheBytes[..count])) return false;
                remaining -= count;
            }

            cached.Position = tail.Offset;
            while (!previous.IsEmpty)
            {
                int count = Math.Min(cacheBytes.Length, previous.Length);
                cached.ReadExactly(cacheBytes[..count]);
                if (!previous[..count].SequenceEqual(cacheBytes[..count])) return false;
                previous = previous[count..];
            }
            return true;
        }

        private static void WriteTail(FileStream stream, long pixelEnd, byte[] tail)
        {
            stream.Position = pixelEnd;
            stream.Write(tail, 0, tail.Length);
            stream.SetLength(checked(pixelEnd + tail.Length));
            // Match synchronous RAW saves: complete writes through the OS file cache.
            // A forced disk flush here also waits for the preceding full-image writes.
            stream.Flush();
        }

        private static Dictionary<string, CVFileProperty> ReadProperties(Stream stream, long pixelEnd, bool forUpdate)
        {
            var result = new Dictionary<string, CVFileProperty>(StringComparer.Ordinal);
            if (stream.Length == pixelEnd) return result;
            long tailLength = stream.Length - pixelEnd;
            if (tailLength < FooterLength || tailLength > MaximumMetadataBytes + FooterLength)
                throw new InvalidDataException("Invalid CV metadata length.");
            stream.Position = stream.Length - FooterLength;
            byte[] footer = ReadExactly(stream, FooterLength);
            if (!footer.Take(Magic.Length).SequenceEqual(Magic))
                throw new InvalidDataException(forUpdate ? "Unrecognized trailing data; refusing to overwrite it." : "Invalid or incomplete CV metadata footer.");
            using (var reader = new BinaryReader(new MemoryStream(footer), Utf8))
            {
                reader.BaseStream.Position = 8;
                if (reader.ReadUInt32() != 1) throw new NotSupportedException("Unsupported CV metadata container version.");
                uint count = reader.ReadUInt32();
                if (reader.ReadInt64() != pixelEnd) throw new InvalidDataException("Metadata does not match the pixel payload.");
                long bodyLength = reader.ReadInt64();
                if (bodyLength != tailLength - FooterLength || count > bodyLength / 12) throw new InvalidDataException("Invalid CV metadata layout.");
                byte[] expectedHash = reader.ReadBytes(32);
                stream.Position = pixelEnd;
                byte[] body = ReadExactly(stream, checked((int)bodyLength));
                using (SHA256 sha = SHA256.Create())
                    if (!sha.ComputeHash(body).SequenceEqual(expectedHash)) throw new InvalidDataException("CV metadata checksum mismatch.");
                using (var entries = new BinaryReader(new MemoryStream(body), Utf8))
                {
                    for (uint i = 0; i < count; i++)
                    {
                        int keyLength = entries.ReadInt32();
                        if (keyLength <= 0 || keyLength > 4096 || keyLength > entries.BaseStream.Length - entries.BaseStream.Position)
                            throw new InvalidDataException("Invalid metadata property kind.");
                        string key = Utf8.GetString(entries.ReadBytes(keyLength));
                        uint version = entries.ReadUInt32();
                        int length = entries.ReadInt32();
                        if (length < 0 || length > entries.BaseStream.Length - entries.BaseStream.Position || result.ContainsKey(key))
                            throw new InvalidDataException("Invalid or duplicate metadata property.");
                        result.Add(key, new CVFileProperty(version, entries.ReadBytes(length)));
                    }
                    if (entries.BaseStream.Position != body.Length) throw new InvalidDataException("Unexpected metadata bytes.");
                }
            }
            return result;
        }

        internal static byte[] CreateInitialTail(IReadOnlyDictionary<string, CVFileProperty> properties, CVCIEFile header, long payloadLength, long pixelEnd)
        {
            if (properties == null || properties.Count == 0) return Array.Empty<byte>();
            ValidatePixelLayout(header.Cols, header.Rows, header.Bpp, header.Channels, payloadLength);
            return Serialize(properties, pixelEnd);
        }

        private static byte[] Serialize(IReadOnlyDictionary<string, CVFileProperty> properties, long pixelEnd)
        {
            var entries = properties.OrderBy(static entry => entry.Key, StringComparer.Ordinal).ToArray();
            int bodyLength = 0;
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value == null || entry.Value.Value.Length > MaximumMetadataBytes)
                    throw new ArgumentException("Invalid metadata property.");
                int kindLength = Utf8.GetByteCount(entry.Key);
                if (kindLength == 0 || kindLength > 4096) throw new ArgumentException("Metadata kind is too long.");
                bodyLength += 3 * sizeof(int) + kindLength + entry.Value.Value.Length;
                if (bodyLength > MaximumMetadataBytes) throw new InvalidDataException("CV metadata exceeds the supported size.");
            }

            byte[] tail = GC.AllocateUninitializedArray<byte>(bodyLength + FooterLength);
            Span<byte> remaining = tail.AsSpan(0, bodyLength);
            foreach (var entry in entries)
            {
                int kindLength = Utf8.GetBytes(entry.Key.AsSpan(), remaining[sizeof(int)..]);
                BinaryPrimitives.WriteInt32LittleEndian(remaining, kindLength);
                remaining = remaining[(sizeof(int) + kindLength)..];
                BinaryPrimitives.WriteUInt32LittleEndian(remaining, entry.Value.Version);
                byte[] value = entry.Value.Value;
                BinaryPrimitives.WriteInt32LittleEndian(remaining[sizeof(uint)..], value.Length);
                value.AsSpan().CopyTo(remaining[(sizeof(uint) + sizeof(int))..]);
                remaining = remaining[(sizeof(uint) + sizeof(int) + value.Length)..];
            }

            Span<byte> footer = tail.AsSpan(bodyLength);
            Magic.AsSpan().CopyTo(footer);
            BinaryPrimitives.WriteUInt32LittleEndian(footer[8..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(footer[12..], (uint)entries.Length);
            BinaryPrimitives.WriteInt64LittleEndian(footer[16..], pixelEnd);
            BinaryPrimitives.WriteInt64LittleEndian(footer[24..], bodyLength);
            SHA256.HashData(tail.AsSpan(0, bodyLength), footer[32..]);
            return tail;
        }

        private static (long Start, long End, CVFilePixelLayout Layout) GetPixelRange(Stream stream)
        {
            stream.Position = 0;
            using (var reader = new BinaryReader(stream, Encoding.ASCII, true))
            {
                if (Encoding.ASCII.GetString(reader.ReadBytes(5)) != "CVCIE") throw new InvalidDataException("Not a ColorVision image.");
                uint version = reader.ReadUInt32();
                if (version < 1 || version > 3) throw new NotSupportedException("Unsupported ColorVision image version.");
                int nameLength = reader.ReadInt32();
                if (nameLength < 0 || nameLength > stream.Length - stream.Position) throw new InvalidDataException("Invalid source file name.");
                stream.Position += nameLength;
                if (version == 3) reader.ReadInt32(); // ND port
                reader.ReadSingle(); // gain
                int channels = reader.ReadInt32();
                if (channels <= 0 || channels > 16) throw new InvalidDataException("Invalid channel count.");
                for (int i = 0; i < channels; i++) reader.ReadSingle();
                int width = reader.ReadInt32(), height = reader.ReadInt32(), bpp = reader.ReadInt32();
                long length = version == 2 ? reader.ReadInt64() : reader.ReadInt32();
                ValidatePixelLayout(width, height, bpp, channels, length);
                if (length > stream.Length - stream.Position)
                    throw new InvalidDataException("Invalid ColorVision pixel payload.");
                return (stream.Position, checked(stream.Position + length), new(width, height, bpp, channels));
            }
        }

        private static void ValidatePixelLayout(int width, int height, int bpp, int channels, long length)
        {
            if (width <= 0 || height <= 0 || channels is <= 0 or > 16 || bpp is not (8 or 16 or 32 or 64)
                || length != checked((long)width * height * channels * (bpp / 8)))
                throw new InvalidDataException("Invalid ColorVision pixel payload.");
        }

        private static byte[] ReadExactly(Stream stream, int length)
        {
            byte[] data = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int read = stream.Read(data, offset, length - offset);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            return data;
        }
    }
}
