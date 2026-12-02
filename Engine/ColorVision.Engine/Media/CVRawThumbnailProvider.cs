using ColorVision.FileIO;
using ColorVision.UI;
using log4net;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using System;
using System.ComponentModel;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Media
{
    /// <summary>
    /// Thumbnail provider for .cvraw and .cvcie files.
    /// Uses OpenCV for image processing and conversion.
    /// </summary>
    [FileExtension(".cvraw|.cvcie")]
    public class CVRawThumbnailProvider : IThumbnailProviderWithDimensions
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(CVRawThumbnailProvider));
        private const long ParallelResizeMinimumPixels = 8L * 1024 * 1024;
        // The band check follows OpenCV 5.0's CPU area weights. Its opt-in IPP approximation has different weights.
        private static readonly Lazy<bool> CanCheckFloatAreaBands = new(() => Cv2.GetVersionString() == "5.0.0"
            && !(Environment.GetEnvironmentVariable("OPENCV_IPP")?.StartsWith("ne", StringComparison.OrdinalIgnoreCase) ?? false));
        // Bound mapped pages and native conversion buffers across every browser and direct caller.
        private static readonly SemaphoreSlim DecodeSlots = new(2, 2);

        // Cache the supported extensions from the attribute for CanHandle consistency
        private static readonly string[] SupportedExtensions;

        static CVRawThumbnailProvider()
        {
            var attr = typeof(CVRawThumbnailProvider)
                .GetCustomAttributes(typeof(FileExtensionAttribute), false)
                .FirstOrDefault() as FileExtensionAttribute;

            SupportedExtensions = attr?.Extensions ?? new[] { ".cvraw", ".cvcie" };
        }

        /// <summary>
        /// Priority order - lower values are checked first.
        /// </summary>
        public int Order => 10;

        // Earlier CVRAW thumbnails could contain process-cache pixels stamped with disk metadata.
        public int GetCacheVersion(string filePath)
            => string.Equals(Path.GetExtension(filePath), ".cvraw", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        /// <summary>
        /// Checks if the file has a supported extension (.cvraw or .cvcie).
        /// Uses the extensions from the FileExtensionAttribute for consistency.
        /// </summary>
        public bool CanHandle(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
                return false;

            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            return SupportedExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Gets the image dimensions from the file header without fully loading the image data.
        /// This is a fast operation that only reads the file header.
        /// </summary>
        public (int width, int height) GetImageDimensions(string filePath)
        {
            if (!File.Exists(filePath) || !CanHandle(filePath))
                return (0, 0);

            try
            {
                using FileStream file = OpenThumbnailSource(filePath);
                int index = CVFileUtil.ReadCIEFileHeader(file, out CVCIEFile fileInfo, maximumChannels: 4);
                using (fileInfo)
                {
                    if (index > 0) return (fileInfo.Cols, fileInfo.Rows);
                }
            }
            catch (Exception ex)
            {
                log.Error($"GetImageDimensions Error for {filePath}: {ex.Message}");
            }

            return (0, 0);
        }

        /// <summary>
        /// Generates a thumbnail for the cvraw/cvcie file.
        /// </summary>
        public async Task<BitmapSource?> GenerateThumbnailAsync(string filePath, int maxSize)
            => (await GenerateThumbnailWithDimensionsAsync(filePath, maxSize, CancellationToken.None).ConfigureAwait(false))?.Thumbnail;

        public async Task<(BitmapSource Thumbnail, int OriginalWidth, int OriginalHeight)?> GenerateThumbnailWithDimensionsAsync(
            string filePath, int maxSize, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (maxSize <= 0 || !CanHandle(filePath)) return null;

            await DecodeSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var result = await Task.Run(() => ReadThumbnail(filePath, maxSize, cancellationToken), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                log.Error($"GenerateThumbnailAsync Error for {filePath}: {ex.Message}");
                return null;
            }
            finally { DecodeSlots.Release(); }
        }

        private static (BitmapSource Thumbnail, int OriginalWidth, int OriginalHeight)? ReadThumbnail(
            string filePath, int maxSize, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(filePath)) return null;
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream file = OpenThumbnailSource(filePath);
            int headerEnd = CVFileUtil.ReadCIEFileHeader(file, out CVCIEFile header, maximumChannels: 4);
            using (header)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (headerEnd <= 0 || header.Rows <= 0 || header.Cols <= 0
                    || header.Bpp is not (8 or 16 or 32 or 64) || header.Channels is not (1 or 3 or 4))
                    return null;

                double scale = Math.Min(1, Math.Min((double)maxSize / header.Cols, (double)maxSize / header.Rows));
                Size size = new((int)(header.Cols * scale), (int)(header.Rows * scale));
                if (size.Width <= 0 || size.Height <= 0) return null;

                // XYZ thumbnails use the embedded X plane, regardless of any associated RAW.
                bool embeddedX = header.Channels == 3 && string.Equals(Path.GetExtension(filePath), ".cvcie", StringComparison.OrdinalIgnoreCase);
                int channels = embeddedX ? 1 : header.Channels;
                long planeBytes = checked((long)header.Rows * header.Cols * (header.Bpp / 8));
                long requiredBytes = checked(planeBytes * header.Channels);
                long sourceBytes = checked(planeBytes * channels);
                if (sourceBytes > Array.MaxLength) return null;
                MatType type = MatType.MakeType(header.Depth, channels);
                CvcieDiskPixels pixels = CvcieDiskPixels.Locate(file, header, headerEnd, requiredBytes, requireExactLength: false);
                BitmapSource thumbnail = ReadDiskThumbnail(file, pixels, header.Rows, header.Cols, type, (int)sourceBytes, size, cancellationToken);
                return (thumbnail, header.Cols, header.Rows);
            }
        }

        // MultiImageViewer indexes thumbnails by disk metadata. A previously opened CVRAW cache
        // entry may contain different pixels after an external rewrite of the file.
        private static FileStream OpenThumbnailSource(string filePath)
            => new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        private static unsafe BitmapSource ReadDiskThumbnail(FileStream file, CvcieDiskPixels pixels,
            int rows, int columns, MatType type, int sourceBytes, Size size, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var mapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
                using var view = mapping.CreateViewAccessor(pixels.Offset, sourceBytes, MemoryMappedFileAccess.Read);
                byte* address = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
                try
                {
                    using Mat source = Mat.FromPixelData(rows, columns, type, (IntPtr)(address + view.PointerOffset));
                    return ResizeToBitmap(source, size, cancellationToken);
                }
                finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using Mat source = new(rows, columns, type);
                pixels.ReadExactly(new Span<byte>((void*)source.Data, sourceBytes), 0, cancellationToken);
                return ResizeToBitmap(source, size, cancellationToken);
            }
        }

        private static BitmapSource ResizeToBitmap(Mat source, Size size, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using Mat thumbnail = new();
            if (!TryResizeFloatArea(source, thumbnail, size, cancellationToken))
            {
                MatType depth = source.Depth();
                using Mat? bytes = depth == MatType.CV_32F || depth == MatType.CV_64F
                    ? MediaHelper.ConvertFloatToDisplayBytes(source, cancellationToken) : null;
                cancellationToken.ThrowIfCancellationRequested();
                ResizeArea(bytes ?? source, thumbnail, size, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var bitmap = thumbnail.ToWriteableBitmap();
            bitmap.Freeze();
            cancellationToken.ThrowIfCancellationRequested();
            return bitmap;
        }

        private static bool TryResizeFloatArea(Mat source, Mat result, Size size, CancellationToken token)
        {
            const int bandBudget = 2 * 1024 * 1024;
            const int chunkSamples = MediaHelper.FloatDisplayChunkSamples;
            if (source.Type() != MatType.CV_32FC1 || !source.IsContinuous()
                || size.Height >= source.Rows || size.Width > source.Cols || source.Total() < ParallelResizeMinimumPixels)
                return false;

            int groups = GreatestCommonDivisor(source.Rows, size.Height);
            int workers = Math.Min(groups, Math.Min(4, Environment.ProcessorCount / 2));
            if (workers < 2) return false;
            int sourceRowsPerGroup = source.Rows / groups;
            int targetRowsPerGroup = size.Height / groups;
            int groupSamples = checked(sourceRowsPerGroup * source.Cols);
            int scratchLimit = (int)Math.Min(bandBudget, source.Total() / (2 * workers) - 2 * chunkSamples);
            if (groupSamples > scratchLimit || !CanCheckFloatAreaBands.Value) return false;
            int groupsPerBand = scratchLimit / groupSamples;

            double scaleY = 1 / ((double)size.Height / source.Rows);
            for (int worker = 0; worker < workers; worker++)
            {
                var (first, last) = GetWorkerRange(worker);
                for (int band = first; band < last; band += groupsPerBand)
                {
                    int count = Math.Min(groupsPerBand, last - band);
                    if (!HasMatchingAreaRows(source.Rows, band * sourceRowsPerGroup, band * targetRowsPerGroup,
                        count * sourceRowsPerGroup, count * targetRowsPerGroup, scaleY, token))
                        return false;
                }
            }

            using Mat samples = source.Reshape(1, 1);
            var (scale, shift) = MediaHelper.GetFloatDisplayTransform(samples, token);
            result.Create(size.Height, size.Width, MatType.CV_8UC1);
            Parallel.For(0, workers, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = token,
            }, worker =>
            {
                var (first, last) = GetWorkerRange(worker);
                int scratchSize = Math.Min(groupsPerBand, last - first) * groupSamples + 2 * chunkSamples;
                using Mat normalized = new();
                using Mat scratch = new(1, scratchSize, MatType.CV_8UC1);

                for (int band = first; band < last; band += groupsPerBand)
                {
                    int count = Math.Min(groupsPerBand, last - band);
                    int start = band * groupSamples;
                    int end = start + count * groupSamples;
                    // Run the original whole-frame conversion chunks so SIMD boundaries stay the same.
                    int paddedStart = start / chunkSamples * chunkSamples;
                    MediaHelper.ConvertFloatDisplayChunks(samples, normalized, scratch.Data, paddedStart, end, scale, shift, token);
                    using Mat bandBytes = Mat.FromPixelData(count * sourceRowsPerGroup, source.Cols, MatType.CV_8UC1,
                        IntPtr.Add(scratch.Data, start - paddedStart));
                    using Mat output = result.RowRange(band * targetRowsPerGroup, (band + count) * targetRowsPerGroup);
                    Cv2.Resize(bandBytes, output, new Size(size.Width, output.Rows), 0, 0, InterpolationFlags.Area);
                }
            });
            return true;

            (int First, int Last) GetWorkerRange(int worker) =>
                ((int)((long)groups * worker / workers), (int)((long)groups * (worker + 1) / workers));
        }

        private static bool HasMatchingAreaRows(int rows, int sourceTop, int targetTop, int inputRows, int outputRows,
            double scale, CancellationToken token)
        {
            if (1 / ((double)outputRows / inputRows) != scale) return false;
            for (int y = 0; y < outputRows; y++)
            {
                if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                AreaWeights whole = AreaWeights.ForRow(targetTop + y, rows, scale);
                AreaWeights band = AreaWeights.ForRow(y, inputRows, scale);
                int first = Math.Min(whole.First, band.First + sourceTop) - 1;
                int last = Math.Max(whole.Last, band.Last + sourceTop);
                for (int sourceRow = first; sourceRow <= last; sourceRow++)
                {
                    if ((sourceRow & 1023) == 0) token.ThrowIfCancellationRequested();
                    if (whole.At(sourceRow) != band.At(sourceRow - sourceTop)) return false;
                }
            }
            return true;
        }

        // Compare the CPU INTER_AREA coefficients before translating a band's row origin.
        private readonly record struct AreaWeights(int First, int Last, float Leading, float Full, float Trailing)
        {
            internal static AreaWeights ForRow(int y, int sourceRows, double scale)
            {
                double start = y * scale;
                double end = start + scale;
                double width = Math.Min(scale, sourceRows - start);
                int last = Math.Min((int)Math.Floor(end), sourceRows - 1);
                int first = Math.Min((int)Math.Ceiling(start), last);
                double leading = first - start;
                double trailing = end - last;
                return new(first, last,
                    leading > 1e-3 ? (float)(leading / width) : 0,
                    (float)(1 / width),
                    trailing > 1e-3 ? (float)(Math.Min(Math.Min(trailing, 1), width) / width) : 0);
            }

            internal float At(int row) => row == First - 1 ? Leading
                : row == Last ? Trailing
                : row >= First && row < Last ? Full : 0;
        }

        private static void ResizeArea(Mat source, Mat result, Size size, CancellationToken cancellationToken)
        {
            int groups = GreatestCommonDivisor(source.Rows, size.Height);
            int sourceRowsPerGroup = source.Rows / groups;
            int targetRowsPerGroup = size.Height / groups;
            int workers = Math.Min(groups, Math.Min(4, Environment.ProcessorCount / 2));
            double scale = (double)sourceRowsPerGroup / targetRowsPerGroup;
            MatType depth = source.Depth();
            // Split only on exact source-row boundaries. A binary-exact vertical scale keeps
            // OpenCV's area weights the same when a band starts at row zero instead of its full-image offset.
            if (workers < 2 || size.Height >= source.Rows || (long)source.Rows * source.Cols < ParallelResizeMinimumPixels
                || (depth != MatType.CV_8U && depth != MatType.CV_16U)
                || (targetRowsPerGroup & (targetRowsPerGroup - 1)) != 0
                || (long)source.Rows * targetRowsPerGroup > (1L << 53)
                || 1 / ((double)targetRowsPerGroup / sourceRowsPerGroup) != scale)
            {
                Cv2.Resize(source, result, size, 0, 0, InterpolationFlags.Area);
                return;
            }

            result.Create(size.Height, size.Width, source.Type());
            Parallel.For(0, workers, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = cancellationToken,
            }, worker =>
            {
                int first = (int)((long)groups * worker / workers);
                int last = (int)((long)groups * (worker + 1) / workers);
                using Mat input = source.RowRange(first * sourceRowsPerGroup, last * sourceRowsPerGroup);
                using Mat output = result.RowRange(first * targetRowsPerGroup, last * targetRowsPerGroup);
                Cv2.Resize(input, output, new Size(size.Width, output.Rows), 0, 0, InterpolationFlags.Area);
            });
        }

        private static int GreatestCommonDivisor(int left, int right)
        {
            while (right != 0) (left, right) = (right, left % right);
            return left;
        }

    }
}
