using ColorVision.FileIO;
using ColorVision.ImageEditor.BatchProcessing;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace ColorVision.Engine.Media
{
    /// <summary>
    /// Adds CVRAW/CVCIE decoding to ImageEditor's format-agnostic batch processor.
    /// </summary>
    public sealed class CVRawBatchImageLoader : IBatchImageLoader
    {
        private static readonly string[] SupportedExtensions = { ".cvraw", ".cvcie" };
        private const int ParallelCopyThreshold = 32 * 1024 * 1024;

        public IReadOnlyCollection<string> Extensions => SupportedExtensions;

        public Mat Load(string filePath)
        {
            Mat? source;
            if (Path.GetExtension(filePath.AsSpan()).Equals(".cvraw", StringComparison.OrdinalIgnoreCase))
            {
                source = TryLoadRaw(filePath);
            }
            else
            {
                using CVCIEFile file = CVFileUtil.OpenLocalCVFileForDisplay(filePath);
                source = TryConvert(file);
                if (source == null && file.Data is { Length: > 0 } && !string.IsNullOrEmpty(file.SrcFileName)
                    && string.Equals(Path.GetExtension(filePath), ".cvcie", StringComparison.OrdinalIgnoreCase))
                {
                    using CVCIEFile embedded = CVFileUtil.OpenLocalCVFileForDisplay(filePath, followAssociatedSource: false);
                    source = TryConvert(embedded);
                }
            }
            return source ?? throw new InvalidOperationException($"无法读取 ColorVision 图像：{filePath}");
        }

        private static Mat? TryLoadRaw(string filePath)
        {
            try
            {
                using Stream stream = CVFileUtil.OpenImageRead(filePath);
                int offset = CVFileUtil.ReadCIEFileHeader(stream, out CVCIEFile file);
                using (file)
                {
                    if (offset <= 0) return null;
                    file.FileExtType = CVType.Raw;
                    if (file.Bpp is 8 or 16 && file.Channels is 1 or 3 or 4)
                        return ReadIntegerRaw(stream, file, offset);

                    return CVFileUtil.ReadCIEFileData(stream, file, offset) ? TryConvert(file) : null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OpenCvSharpException or ArgumentException)
            {
                return null;
            }
        }

        private static unsafe Mat? ReadIntegerRaw(Stream stream, CVCIEFile file, int offset)
        {
            if (file.Rows <= 0 || file.Cols <= 0) return null;
            int bytesPerPixel = file.Channels * (file.Bpp / 8);
            long pixelCount = (long)file.Rows * file.Cols;
            if (pixelCount > Array.MaxLength / bytesPerPixel) return null;
            int length = (int)(pixelCount * bytesPerPixel);
            // The batch layout must fill the declared payload. Optional file metadata can follow it.
            if (CvcieDiskPixels.TryGetPayloadOffset(stream, file, offset, out long declared) is not long payloadStart || declared != length)
                return null;

            MatType type = MatType.MakeType(file.Depth, file.Channels);
            var image = new Mat(file.Rows, file.Cols, type);
            try
            {
                nint target = image.Data;
                if (length < ParallelCopyThreshold || Environment.ProcessorCount < 2
                    || !CVFileReadCache.TryUseCachedRange(stream, payloadStart, length, bytes => CopyCachedPixels(bytes, target)))
                    stream.ReadExactly(new Span<byte>(target.ToPointer(), length));
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private static unsafe void CopyCachedPixels(ReadOnlySpan<byte> bytes, nint target)
        {
            // Split the work of committing fresh native pages while the cache snapshot is borrowed.
            int first = bytes.Length / 2;
            int second = bytes.Length - first;
            fixed (byte* buffer = bytes)
            {
                nint source = (nint)buffer;
                Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2, TaskScheduler = TaskScheduler.Default },
                    () => Buffer.MemoryCopy(source.ToPointer(), target.ToPointer(), first, first),
                    () => Buffer.MemoryCopy((source + first).ToPointer(), (target + first).ToPointer(), second, second));
            }
        }

        private static Mat? TryConvert(CVCIEFile file)
        {
            if (file.Data is not { Length: > 0 }) return null;
            Mat? source = file.ToMat(showErrors: false);
            if (source == null || source.Empty())
            {
                source?.Dispose();
                return null;
            }

            // An associated CIE can still arrive as three complete integer planes.
            if (file.FileExtType == CVType.CIE && file.Channels == 3 && file.Bpp is 8 or 16)
            {
                using (source) return source.Clone();
            }
            // Array-backed Mats hold their own pin. Disposing the file only clears its reference.
            return source;
        }
    }
}
