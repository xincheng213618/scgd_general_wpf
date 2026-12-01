using ColorVision.Algorithms;
using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Algorithms
{
    /// <summary>Single WPF file-to-canonical-buffer boundary shared by interactive and batch hosts.</summary>
    internal static class AlgorithmReferenceImageLoader
    {
        private const long MinimumParallelChecksumBytes = 64L * 1024 * 1024;

        public static AlgorithmInput LoadTransferred(string role, string filePath, string colorSpace = "encoded-device-values",
            BatchCache? cache = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(role);
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            string fullPath = Path.GetFullPath(filePath);
            FileInfo file = new(fullPath);
            if (!file.Exists) throw new FileNotFoundException($"Reference image '{role}' does not exist.", fullPath);
            bool overlap = cache == null && Environment.ProcessorCount > 1 && file.Length >= MinimumParallelChecksumBytes;
            // Both reads use one handle that excludes writers and replacement until the snapshot is complete.
            using FileStream stream = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                overlap ? 64 * 1024 : 4096, overlap ? FileOptions.Asynchronous : FileOptions.None);
            string checksum;
            AlgorithmImageBuffer image;
            if (overlap && stream.Length >= MinimumParallelChecksumBytes)
            {
                (image, checksum) = DecodeAndHash(stream, role, cancellationToken);
            }
            else
            {
                checksum = FormatChecksum(SHA256.HashData(stream));
                cancellationToken.ThrowIfCancellationRequested();
                image = cache == null ? Decode(stream, role) : cache.GetOrDecode(role, fullPath, checksum, stream);
            }
            return new AlgorithmInput
            {
                Name = role,
                Image = image,
                Ownership = AlgorithmInputOwnership.Transferred,
                SourceUri = fullPath,
                Checksum = checksum,
                ColorSpace = colorSpace,
            };
        }

        private static string FormatChecksum(ReadOnlySpan<byte> digest)
            => $"sha256:{Convert.ToHexString(digest).ToLowerInvariant()}";

        private static (AlgorithmImageBuffer Image, string Checksum) DecodeAndHash(
            FileStream stream, string role, CancellationToken cancellationToken)
        {
            // The overlapped handle keeps the hash offsets independent of WIC's seeks.
            SafeFileHandle handle = stream.SafeFileHandle;
            Task<string> pendingChecksum = Task.Run(() => HashAtOffsets(handle));

            AlgorithmImageBuffer? image = null;
            try
            {
                string checksum;
                try { image = Decode(stream, role); }
                finally
                {
                    checksum = pendingChecksum.GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return (image, checksum);
            }
            catch
            {
                image?.Dispose();
                throw;
            }
        }

        private static string HashAtOffsets(SafeFileHandle handle)
        {
            const int blockBytes = 256 * 1024;
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(blockBytes);
            try
            {
                long offset = 0;
                int count;
                while ((count = RandomAccess.Read(handle, buffer.AsSpan(0, blockBytes), offset)) != 0)
                {
                    hash.AppendData(buffer.AsSpan(0, count));
                    offset += count;
                }
                return FormatChecksum(hash.GetHashAndReset());
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        private static AlgorithmImageBuffer Decode(Stream stream, string role)
        {
            stream.Position = 0;
            var frames = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None).Frames;
            // The owned pixel copy completes before the stream closes. Preserve eager WPF color
            // processing and validation of later frames when either can affect the result.
            if (frames.Count > 1 || (frames.Count == 1 && MayHaveColorContext(frames[0])))
            {
                stream.Position = 0;
                frames = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames;
            }
            if (frames.Count == 0) throw new InvalidDataException($"Reference image '{role}' has no readable frame.");
            BitmapSource frame = frames[0];
            _ = ImageAlgorithmInputFactory.FromPixelFormat(frame.Format);
            return ImageAlgorithmInputFactory.Copy(frame);
        }

        private static bool MayHaveColorContext(BitmapFrame frame)
        {
            try { return frame.ColorContexts is { Count: > 0 }; }
            catch (Exception error) when (error is NotSupportedException or InvalidOperationException
                or ArgumentException or FileFormatException or IOException or System.Runtime.InteropServices.COMException)
            {
                return true;
            }
        }

        public static IReadOnlyList<AlgorithmInput> LoadEnabledReferences(ImagingCorrectionParameters parameters,
            BatchCache? cache = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            List<AlgorithmInput> inputs = new(4);
            try
            {
                Add(parameters.EnableDarkFrame, "dark-frame", parameters.DarkFramePath);
                Add(parameters.EnableFlatField, "flat-field", parameters.FlatFieldPath);
                Add(parameters.EnableShading, "shading-reference", parameters.ShadingReferencePath);
                Add(parameters.EnableBadPixelCorrection, "bad-pixel-map", parameters.BadPixelMapPath);
                cancellationToken.ThrowIfCancellationRequested();
                return inputs;
            }
            catch
            {
                foreach (AlgorithmInput input in inputs) input.Image.Dispose();
                throw;
            }

            void Add(bool enabled, string role, string path)
            {
                if (!enabled) return;
                if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException($"Correction stage '{role}' is enabled, but no reference image path is configured.");
                inputs.Add(LoadTransferred(role, path, cache: cache, cancellationToken: cancellationToken));
            }
        }

        /// <summary>Retains at most one verified pixel snapshot per correction role for one sequential batch.</summary>
        internal sealed class BatchCache : IDisposable
        {
            private sealed record Entry(string Path, string Checksum, AlgorithmImageBuffer Image);

            private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

            internal AlgorithmImageBuffer GetOrDecode(string role, string path, string checksum, Stream stream)
            {
                if (_entries.TryGetValue(role, out Entry? previous)
                    && string.Equals(previous.Path, path, StringComparison.OrdinalIgnoreCase)
                    && previous.Checksum == checksum)
                    return previous.Image.RetainReadOnly();

                AlgorithmImageBuffer image = Decode(stream, role);
                _entries[role] = new Entry(path, checksum, image);
                previous?.Image.Dispose();
                return image.RetainReadOnly();
            }

            public void Dispose()
            {
                foreach (Entry entry in _entries.Values) entry.Image.Dispose();
                _entries.Clear();
            }
        }
    }
}
