using ColorVision.ImageEditor.Tif;
using OpenCvSharp;
using System;
using System.Buffers;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Media
{
    /// <summary>Exports one immutable image-content snapshot, independently of its original file.</summary>
    public static class CalibratedImageExport
    {
        private const long LargeRgb48PngMinimumPixels = 3840L * 2160;

        public static string Save(BitmapSource pixels, ColorVisionTiffParameters? parameters, string fileName)
        {
            ArgumentNullException.ThrowIfNull(pixels);
            ColorVisionTiffParameters? copy = null;
            if (parameters != null) ColorVisionTiffParameters.TryParse(parameters.ToJson(), out copy);
            string? expectedPixelHash = null;
            if (copy != null)
            {
                if (copy.Rows != pixels.PixelHeight || copy.Cols != pixels.PixelWidth
                    || !HasMatchingLayout(copy, pixels) || string.IsNullOrEmpty(copy.PixelSha256))
                    copy.PixelRole = "display";
                else
                    expectedPixelHash = copy.PixelSha256;
            }
            System.Windows.Media.PixelFormat pixelFormat = pixels.Format;
            MatType type = pixelFormat == PixelFormats.Gray8 ? MatType.CV_8UC1
                : pixelFormat == PixelFormats.Gray16 ? MatType.CV_16UC1
                : pixelFormat == PixelFormats.Gray32Float ? MatType.CV_32FC1
                : pixelFormat == PixelFormats.Rgb48 ? MatType.CV_16UC3
                : pixelFormat == PixelFormats.Rgb24 || pixelFormat == PixelFormats.Bgr24 ? MatType.CV_8UC3
                : throw new NotSupportedException($"Lossless measurement export does not support {pixelFormat}.");
            if (pixelFormat == PixelFormats.Rgb48 && pixels.IsFrozen && Ssse3.IsSupported
                && VExportCIE.DefaultPngCompressionLevel == VExportCIE.AutomaticPngCompressionLevel
                && (long)pixels.PixelWidth * pixels.PixelHeight >= LargeRgb48PngMinimumPixels
                && string.Equals(Path.GetExtension(fileName), ".png", StringComparison.OrdinalIgnoreCase))
                return SaveRgb48Png(pixels, copy, fileName, expectedPixelHash);

            using Mat image = new(pixels.PixelHeight, pixels.PixelWidth, type);
            int stride = checked((int)image.Step());
            int length = checked(stride * pixels.PixelHeight);
            bool swapRedBlue = pixelFormat == PixelFormats.Rgb24 || pixelFormat == PixelFormats.Rgb48;
            const int rgbBufferBytes = 4 * 1024 * 1024;
            if (swapRedBlue && length > rgbBufferBytes)
                CopyRgbPixelsForEncoding(pixels, image, stride, Math.Max(1, rgbBufferBytes / stride));
            else
            {
                pixels.CopyPixels(Int32Rect.Empty, image.Data, length, stride);
                if (swapRedBlue) Cv2.CvtColor(image, image, ColorConversionCodes.RGB2BGR);
            }
            ImageFormat format = Path.GetExtension(fileName).ToLowerInvariant() switch
            {
                ".tif" or ".tiff" => ImageFormat.Tiff,
                ".png" => ImageFormat.Png,
                _ => throw new NotSupportedException("Measurement export supports TIFF and PNG only.")
            };
            return SaveCore(image, copy, fileName, format, VExportCIE.DefaultTiffCompression,
                VExportCIE.DefaultPngCompressionLevel, VExportCIE.DefaultJpegQuality, expectedPixelHash);
        }

        private static string SaveRgb48Png(BitmapSource pixels, ColorVisionTiffParameters? parameters, string fileName,
            string? expectedPixelHash)
            => SaveEncodedFile(fileName, temporaryPath =>
            {
                // Both readers consume the same frozen snapshot. Keep hashing off the encoding thread when possible.
                Task<string>? binding = parameters != null && Environment.ProcessorCount > 1
                    ? Task.Run(() => HashRgb48Pixels(pixels)) : null;
                string? hash;
                try { hash = Rgb48PngEncoder.WriteRgb48(temporaryPath, pixels, parameters != null && binding == null); }
                finally
                {
                    if (binding != null) hash = binding.GetAwaiter().GetResult();
                }

                if (parameters != null)
                {
                    parameters.PixelSha256 = hash;
                    parameters.PixelChannels = 3;
                    parameters.PixelLayout = "Rgb48";
                    ApplyExpectedPixelRole(parameters, expectedPixelHash);
                    PngParameterWriter.Write(temporaryPath, parameters.ToJson(), checkCanonicalTrailer: true);
                }
            });

        private static string HashRgb48Pixels(BitmapSource pixels)
        {
            int width = pixels.PixelWidth, height = pixels.PixelHeight;
            int rowBytes = checked(width * 6);
            int rows = Math.Max(1, (512 * 1024) / rowBytes);
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(rows * rowBytes);
            try
            {
                for (int top = 0; top < height;)
                {
                    int count = Math.Min(rows, height - top);
                    pixels.CopyPixels(new Int32Rect(0, top, width, count), buffer, rowBytes, 0);
                    hash.AppendData(buffer.AsSpan(0, count * rowBytes));
                    top += count;
                }
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        private static void CopyRgbPixelsForEncoding(BitmapSource pixels, Mat image, int stride, int rowsPerBlock)
        {
            int width = image.Cols, height = image.Rows;
            // Convert into the final matrix from a reusable block. In-place CvtColor clones its input.
            using Mat rgb = new(rowsPerBlock, width, image.Type());
            for (int top = 0; top < height;)
            {
                int rows = Math.Min(rowsPerBlock, height - top);
                pixels.CopyPixels(new Int32Rect(0, top, width, rows), rgb.Data, checked(stride * rows), stride);
                using Mat bgr = image.RowRange(top, top + rows);
                using Mat? tail = rows == rowsPerBlock ? null : rgb.RowRange(0, rows);
                Cv2.CvtColor(tail ?? rgb, bgr, ColorConversionCodes.RGB2BGR);
                top += rows;
            }
        }

        private static bool HasMatchingLayout(ColorVisionTiffParameters parameters, BitmapSource pixels)
        {
            bool rgb24 = pixels.Format == PixelFormats.Rgb24 || pixels.Format == PixelFormats.Bgr24;
            bool layoutMatches = string.Equals(parameters.PixelLayout, pixels.Format.ToString(), StringComparison.Ordinal)
                || rgb24 && parameters.PixelLayout is "Rgb24" or "Bgr24";
            int channels = rgb24 || pixels.Format == PixelFormats.Rgb48 ? 3 : 1;
            return layoutMatches && parameters.PixelChannels == channels
                && parameters.Bpp == pixels.Format.BitsPerPixel / channels;
        }

        internal static string SaveCore(Mat src, ColorVisionTiffParameters? parameters, string fileName,
            ImageFormat format, int tiffCompression, int pngCompression, int jpegQuality, string? expectedPixelHash = null)
            => SaveEncodedFile(fileName, temporaryPath =>
            {
                // PNG has no floating point sample representation. Never let the codec silently quantize XYZ.
                bool png = IsFormat(format, ImageFormat.Png);
                MatType depth = png ? src.Depth() : default;
                if (png && depth != MatType.CV_8U && depth != MatType.CV_16U)
                    throw new NotSupportedException("PNG cannot preserve floating point measurement samples; export TIFF instead.");
                bool largeAutomaticRgb48Png = png && pngCompression == VExportCIE.AutomaticPngCompressionLevel
                    && depth == MatType.CV_16U && src.Channels() == 3 && (long)src.Cols * src.Rows >= LargeRgb48PngMinimumPixels;
                bool bindDuringEncoding = parameters != null && largeAutomaticRgb48Png && Environment.ProcessorCount > 1;
                if (parameters != null && !bindDuringEncoding)
                    BindForExport(parameters, src, expectedPixelHash);
                if (IsFormat(format, ImageFormat.Tiff))
                {
                    if (!Cv2.ImWrite(temporaryPath, src, [new ImageEncodingParam(ImwriteFlags.TiffCompression, tiffCompression)]))
                        throw new IOException("Unable to encode TIFF image.");
                    if (parameters != null) TiffImageDescriptionWriter.Write(temporaryPath, parameters.ToJson());
                }
                else if (png)
                {
                    // Both operations read the same immutable pixels. Join the binding before
                    // metadata is written or the caller can dispose the source, even on failure.
                    Task? binding = bindDuringEncoding
                        ? Task.Run(() => BindForExport(parameters!, src, expectedPixelHash))
                        : null;
                    bool written;
                    try
                    {
                        if (pngCompression != VExportCIE.AutomaticPngCompressionLevel)
                            written = Cv2.ImWrite(temporaryPath, src, [new ImageEncodingParam(ImwriteFlags.PngCompression, pngCompression)]);
                        else if (largeAutomaticRgb48Png && Ssse3.IsSupported
                            && string.Equals(Path.GetExtension(temporaryPath), ".png", StringComparison.OrdinalIgnoreCase))
                        {
                            Rgb48PngEncoder.Write(temporaryPath, src);
                            written = true;
                        }
                        else if (largeAutomaticRgb48Png)
                            // Larger IDAT chunks reduce writes while keeping the default compression and filter.
                            written = Cv2.ImWrite(temporaryPath, src, [new ImageEncodingParam(ImwriteFlags.PngZlibBufferSize, 256 * 1024)]);
                        else
                            written = Cv2.ImWrite(temporaryPath, src);
                    }
                    finally { binding?.GetAwaiter().GetResult(); }
                    if (!written) throw new IOException("Unable to encode PNG image.");
                    if (parameters != null) PngParameterWriter.Write(temporaryPath, parameters.ToJson(), checkCanonicalTrailer: true);
                }
                else if (IsFormat(format, ImageFormat.Bmp) || IsFormat(format, ImageFormat.Jpeg))
                {
                    using Mat image = VExportCIE.CreateBmpCompatibleMat(src);
                    bool written = IsFormat(format, ImageFormat.Jpeg)
                        ? Cv2.ImWrite(temporaryPath, image, [new ImageEncodingParam(ImwriteFlags.JpegQuality, jpegQuality)])
                        : Cv2.ImWrite(temporaryPath, image);
                    if (!written) throw new IOException("Unable to encode image.");
                }
                else throw new NotSupportedException($"Unsupported export image format: {format}.");
            });

        private static string SaveEncodedFile(string fileName, Action<string> encode)
        {
            string fullPath = Path.GetFullPath(fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            string temporaryPath = Path.Combine(Path.GetDirectoryName(fullPath)!, $".__colorvision_{Guid.NewGuid():N}{Path.GetExtension(fullPath)}");
            try
            {
                encode(temporaryPath);
                File.Move(temporaryPath, fullPath, overwrite: true);
                return fullPath;
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }

        private static void BindForExport(ColorVisionTiffParameters parameters, Mat image, string? expectedPixelHash)
        {
            BindPixels(parameters, image);
            ApplyExpectedPixelRole(parameters, expectedPixelHash);
        }

        private static void ApplyExpectedPixelRole(ColorVisionTiffParameters parameters, string? expectedPixelHash)
        {
            if (expectedPixelHash != null && !string.Equals(expectedPixelHash, parameters.PixelSha256, StringComparison.OrdinalIgnoreCase))
                parameters.PixelRole = "display";
        }

        internal static unsafe void BindPixels(ColorVisionTiffParameters parameters, Mat image)
        {
            int channels = image.Channels();
            int bytesPerSample = checked((int)image.ElemSize1());
            int width = image.Cols;
            int height = image.Rows;
            int rowLength = checked(width * channels * bytesPerSample);
            MatType depth = image.Depth();
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (channels != 3)
            {
                if (image.IsContinuous() && (long)rowLength * height <= int.MaxValue)
                    hash.AppendData(new ReadOnlySpan<byte>((void*)image.Data, rowLength * height));
                else
                    for (int row = 0; row < height; row++)
                        hash.AppendData(new ReadOnlySpan<byte>((void*)image.Ptr(row), rowLength));
            }
            else if (rowLength > 0 && (depth == MatType.CV_8U || depth == MatType.CV_16U || depth == MatType.CV_32F))
            {
                // Hash canonical RGB without changing encoder pixels or allocating another full frame.
                int rowsPerBlock = Math.Max(1, (512 * 1024) / rowLength);
                using Mat rgb = new();
                for (int top = 0; top < height;)
                {
                    int rows = Math.Min(rowsPerBlock, height - top);
                    using Mat bgr = image.RowRange(top, top + rows);
                    Cv2.CvtColor(bgr, rgb, ColorConversionCodes.BGR2RGB);
                    hash.AppendData(new ReadOnlySpan<byte>((void*)rgb.Data, rowLength * rows));
                    top += rows;
                }
            }
            else
            {
                // Keep byte-wise canonicalization for depths unsupported by CvtColor.
                byte[] row = new byte[rowLength];
                for (int y = 0; y < height; y++)
                {
                    new ReadOnlySpan<byte>((void*)image.Ptr(y), rowLength).CopyTo(row);
                    for (int x = 0; x < width; x++)
                        for (int sampleByte = 0; sampleByte < bytesPerSample; sampleByte++)
                        {
                            int first = x * channels * bytesPerSample + sampleByte;
                            int last = first + 2 * bytesPerSample;
                            (row[first], row[last]) = (row[last], row[first]);
                        }
                    hash.AppendData(row);
                }
            }
            parameters.PixelSha256 = Convert.ToHexString(hash.GetHashAndReset());
            parameters.PixelChannels = channels;
            parameters.PixelLayout = channels == 3 ? bytesPerSample == 1 ? "Bgr24" : "Rgb48"
                : depth == MatType.CV_32F ? "Gray32Float" : bytesPerSample == 2 ? "Gray16" : "Gray8";
        }

        private static bool IsFormat(ImageFormat value, ImageFormat expected) => value.Guid == expected.Guid;
    }
}
