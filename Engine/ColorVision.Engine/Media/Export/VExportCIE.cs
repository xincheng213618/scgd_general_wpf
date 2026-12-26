using ColorVision.Common.MVVM;
using ColorVision.FileIO;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.POI;
using ColorVision.ImageEditor.Tif;
using ColorVision.Solution.Mru;
using log4net;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace ColorVision.Engine.Media
{
    public class VExportCIE : ViewModelBase
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(VExportCIE));
        private static readonly IReadOnlyDictionary<string, CVFileProperty> EmptyProperties = ReadOnlyDictionary<string, CVFileProperty>.Empty;
        private readonly LocalCameraPreview? capturedRaw;
        internal bool HasCapturedSource => capturedRaw != null;
        public string SourceDisplayName => string.IsNullOrWhiteSpace(FilePath) ? capturedRaw?.Metadata.CaptureTime.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) ?? string.Empty : FilePath;

        public const int DefaultTiffCompression = 5;
        public const int ZipTiffCompression = 8;
        public const int AutomaticPngCompressionLevel = -1;
        public const int DefaultPngCompressionLevel = AutomaticPngCompressionLevel;
        public const int DefaultJpegQuality = 100;

        private static readonly IReadOnlyDictionary<string, ImageFormat> CvRawExportImageFormats = new Dictionary<string, ImageFormat>
        {
            ["TIFF Image (*.tif;*.tiff)"] = ImageFormat.Tiff,
            ["PNG Image (*.png)"] = ImageFormat.Png,
            ["JPEG Image (*.jpg;*.jpeg)"] = ImageFormat.Jpeg,
        };

        private static readonly IReadOnlyDictionary<string, ImageFormat> CvcieExportImageFormats = new Dictionary<string, ImageFormat>
        {
            ["TIFF Image (*.tif;*.tiff)"] = ImageFormat.Tiff,
        };

        public IReadOnlyDictionary<string, int> TiffCompressionOptions { get; } = new Dictionary<string, int>
        {
            ["LZW"] = DefaultTiffCompression,
            ["ZIP"] = ZipTiffCompression,
        };

        public static void SaveTo(VExportCIE export, Mat src, string fileName)
        {
            SaveTo(export, src, fileName, null);
        }

        private static void SaveTo(VExportCIE export, Mat src, string fileName, ColorVisionTiffParameters? parameters)
        {
            ArgumentNullException.ThrowIfNull(export);
            ArgumentNullException.ThrowIfNull(src);
            if (src.Empty())
            {
                throw new InvalidOperationException("Cannot export an empty image.");
            }

            fileName = Path.ChangeExtension(fileName.TrimEnd('.'), GetFileExtension(export.ExportImageFormat));
            export.CoverFilePath = CalibratedImageExport.SaveCore(src, parameters, fileName, export.ExportImageFormat,
                export.TiffCompression, export.PngCompressionLevel, export.JpegQuality);
        }

        private static bool IsFormat(ImageFormat value, ImageFormat expected)
        {
            return value.Guid == expected.Guid;
        }

        private static string GetFileExtension(ImageFormat imageFormat)
        {
            if (IsFormat(imageFormat, ImageFormat.Tiff))
                return ".tiff";
            if (IsFormat(imageFormat, ImageFormat.Bmp))
                return ".bmp";
            if (IsFormat(imageFormat, ImageFormat.Png))
                return ".png";
            if (IsFormat(imageFormat, ImageFormat.Jpeg))
                return ".jpg";
            throw new NotSupportedException($"Unsupported export image format: {imageFormat}.");
        }

        public static Mat CreateBmpCompatibleMat(Mat src)
        {
            ArgumentNullException.ThrowIfNull(src);
            if (src.Empty())
            {
                throw new InvalidOperationException("Cannot export an empty image.");
            }
            if (src.Depth() == MatType.CV_8U)
            {
                return src.Clone();
            }

            Mat dst = new();
            if (src.Depth() == MatType.CV_16U)
            {
                src.ConvertTo(dst, MatType.CV_8U, 1.0 / 256.0);
                return dst;
            }

            using Mat normalized = new();
            Cv2.Normalize(src, normalized, 0, 255, NormTypes.MinMax);
            normalized.ConvertTo(dst, MatType.CV_8U);
            return dst;
        }

        internal static Mat CreateMatFromCVCIEFile(CVCIEFile fileInfo)
        {
            ValidateImageBuffer(fileInfo, fileInfo.Channels, fileInfo.Data);
            return Mat.FromPixelData(fileInfo.Rows, fileInfo.Cols, MatType.MakeType(fileInfo.Depth, fileInfo.Channels), fileInfo.Data);
        }

        internal static Mat CreateSourceMat(CVCIEFile fileInfo, ColorCalibrationSnapshot? calibration)
        {
            if (calibration == null || calibration.InterleavedBgr || fileInfo.Channels != 3)
                return CreateMatFromCVCIEFile(fileInfo);
            ValidateImageBuffer(fileInfo, fileInfo.Channels, fileInfo.Data);
            GCHandle pin = GCHandle.Alloc(fileInfo.Data, GCHandleType.Pinned);
            try { return CreatePlanarBgrMat(fileInfo, pin.AddrOfPinnedObject(), GetSingleChannelByteCount(fileInfo)); }
            finally { pin.Free(); }
        }

        private static Mat CreatePlanarBgrMat(CVCIEFile fileInfo, IntPtr start, long planeBytes)
        {
            MatType type = MatType.MakeType(fileInfo.Depth, 1);
            using Mat red = Mat.FromPixelData(fileInfo.Rows, fileInfo.Cols, type, start);
            using Mat green = Mat.FromPixelData(fileInfo.Rows, fileInfo.Cols, type, checked(start + (nint)planeBytes));
            using Mat blue = Mat.FromPixelData(fileInfo.Rows, fileInfo.Cols, type, checked(start + (nint)(planeBytes * 2)));
            Mat output = new();
            try { Cv2.Merge([blue, green, red], output); return output; }
            catch { output.Dispose(); throw; }
        }

        private static long GetPlaneByteLength(CVCIEFile fileInfo)
        {
            if (fileInfo.Rows <= 0 || fileInfo.Cols <= 0)
                throw new InvalidDataException($"Invalid image size: {fileInfo.Rows}x{fileInfo.Cols}.");
            int bytesPerPixel = GetBytesPerPixel(fileInfo.Bpp);
            return checked((long)fileInfo.Cols * fileInfo.Rows * bytesPerPixel);
        }

        private static int GetSingleChannelByteCount(CVCIEFile fileInfo)
        {
            long count = GetPlaneByteLength(fileInfo);
            if (count > Array.MaxLength)
            {
                throw new InvalidDataException("Image channel data is too large.");
            }
            return (int)count;
        }

        private static void ValidateImageBuffer(CVCIEFile fileInfo, int channels, byte[] data)
        {
            if (fileInfo.Rows <= 0 || fileInfo.Cols <= 0)
            {
                throw new InvalidDataException($"Invalid image size: {fileInfo.Rows}x{fileInfo.Cols}.");
            }
            if (channels <= 0)
            {
                throw new InvalidDataException($"Invalid channel count: {channels}.");
            }

            int bytesPerPixel = GetBytesPerPixel(fileInfo.Bpp);
            long expectedLength = checked((long)fileInfo.Rows * fileInfo.Cols * channels * bytesPerPixel);
            if (data == null || data.LongLength < expectedLength)
            {
                throw new InvalidDataException($"Image data length is insufficient. Expected at least {expectedLength}, actual {data?.LongLength ?? 0}.");
            }
        }

        private static int GetBytesPerPixel(int bpp)
        {
            return bpp switch
            {
                8 => 1,
                16 => 2,
                32 => 4,
                64 => 8,
                _ => throw new NotSupportedException($"Unsupported bit depth: {bpp}."),
            };
        }

        private static string? ResolveAssociatedSourcePath(string cieFilePath, string? associatedSourcePath)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(cieFilePath)) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(associatedSourcePath))
            {
                string candidate = Path.IsPathRooted(associatedSourcePath)
                    ? associatedSourcePath
                    : Path.Combine(directory, associatedSourcePath);
                if (File.Exists(candidate))
                    return candidate;
            }

            string fallback = Path.Combine(directory, Path.GetFileNameWithoutExtension(cieFilePath) + ".cvraw");
            return File.Exists(fallback) ? fallback : null;
        }

        internal static ColorVisionTiffParameters CreateTiffParameters(CVCIEFile fileInfo, string exportedChannel,
            IReadOnlyDictionary<string, CVFileProperty>? properties = null)
        {
            ColorVisionTiffParameters parameters = new()
            {
                SourceType = fileInfo.FileExtType switch
                {
                    CVType.Raw => "CVRAW",
                    CVType.Src => "CVSRC",
                    CVType.CIE => "CVCIE",
                    _ => fileInfo.FileExtType.ToString().ToUpperInvariant(),
                },
                ExportedChannel = exportedChannel,
                InputFileName = string.IsNullOrWhiteSpace(fileInfo.FilePath) ? null : Path.GetFileName(fileInfo.FilePath),
                AssociatedSourceFileName = string.IsNullOrWhiteSpace(fileInfo.SrcFileName) ? null : Path.GetFileName(fileInfo.SrcFileName),
                FileVersion = fileInfo.Version,
                Rows = fileInfo.Rows,
                Cols = fileInfo.Cols,
                Bpp = fileInfo.Bpp,
                SourceChannels = fileInfo.Channels,
                NdPort = fileInfo.NDPort,
                Gain = fileInfo.Gain,
                Exposure = fileInfo.Exp == null ? [] : (float[])fileInfo.Exp.Clone(),
            };
            (parameters.Acquisition, parameters.CalibrationSummary) = properties != null ? CameraFileMetadata.Read(properties)
                : string.IsNullOrWhiteSpace(fileInfo.FilePath) ? default : CameraFileMetadata.Read(fileInfo.FilePath);
            if (parameters.Acquisition?.NdPort is int ndPort) parameters.NdPort = ndPort;
            return parameters;
        }

        internal static ColorCalibrationSnapshot? ReadCalibration(IReadOnlyDictionary<string, CVFileProperty> properties, CVCIEFile header)
        {
            if (header.FileExtType != CVType.Raw) return null;
            try
            {
                return ColorCalibrationSnapshot.Read(properties, header);
            }
            catch (Exception ex)
            {
                Log.Warn("Acquisition parameters cannot be replayed; exporting source pixels only.", ex);
                return null;
            }
        }

        private static CVType GetExportFileType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cvraw" => CVType.Raw,
            ".cvsrc" => CVType.Src,
            _ => CVType.CIE
        };

        private static int ReadExportHeader(Stream input, string path, out CVCIEFile header)
        {
            int index = CVFileUtil.ReadCIEFileHeader(input, out header);
            header.FileExtType = GetExportFileType(path);
            header.FilePath = path;
            return index;
        }

        private static IReadOnlyDictionary<string, CVFileProperty> ReadExportProperties(Stream input)
        {
            try { return CVFileMetadata.ReadFromStream(input); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException or NotSupportedException or UnauthorizedAccessException)
            {
                Log.Warn("Optional image export parameters are unavailable.", ex);
                return EmptyProperties;
            }
        }

        internal static CVCIEFile? ReadExportSource(string path, out IReadOnlyDictionary<string, CVFileProperty> properties,
            CancellationToken cancellationToken)
        {
            properties = EmptyProperties;
            CVCIEFile? source = null;
            try
            {
                using (Stream input = CVFileReadCache.OpenRead(path, populateCache: false))
                {
                    int index = ReadExportHeader(input, path, out source);
                    if (index <= 0 || !CVFileUtil.ReadCIEFileData(input, source, index)) return null;
                    cancellationToken.ThrowIfCancellationRequested();
                    properties = ReadExportProperties(input);
                }
                CVCIEFile result = source;
                source = null;
                return result;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("Unable to read image export source.", ex);
                return null;
            }
            finally { source?.Dispose(); }
        }

        internal static Mat ReadRawBatchExportImage(string path, CancellationToken cancellationToken,
            out ColorVisionTiffParameters parameters)
        {
            using Stream input = CVFileReadCache.OpenRead(path, populateCache: false);
            int index = ReadExportHeader(input, path, out CVCIEFile raw);
            using var header = raw;
            if (index <= 0 || raw.Channels <= 0) throw new InvalidDataException("无法读取 CVRAW 文件头。");
            long planeBytes = GetPlaneByteLength(raw);
            long imageBytes = checked(planeBytes * raw.Channels);
            if (ReadRawExportPayloadLength(input, index, raw.Version) < imageBytes)
                throw new InvalidDataException("无法读取完整的 CVRAW 图像数据。");

            var properties = ReadExportProperties(input);
            ColorCalibrationSnapshot? calibration = ReadCalibration(properties, raw);
            parameters = CreateTiffParameters(raw, "Src", properties);
            parameters.PixelRole = "calibration-input";
            if (calibration != null)
            {
                parameters.CalibrationSummary = calibration.ToSummary();
                parameters.Calibration = JToken.FromObject(calibration with { InterleavedBgr = true });
                parameters.Exposure = (float[])calibration.Exposure.Clone();
            }

            return ReadRawExportMat(input, raw, planeBytes, imageBytes, calibration, cancellationToken);
        }

        private static long ReadRawExportPayloadLength(Stream input, int index, uint version)
        {
            input.Position = index;
            using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
            long declaredBytes = version == 2 ? reader.ReadInt64() : reader.ReadInt32();
            return declaredBytes > 0 && declaredBytes <= input.Length - input.Position ? declaredBytes : -1;
        }

        private static Mat? TryReadExactRgb48Source(Stream input, int index, CVCIEFile raw,
            ColorCalibrationSnapshot? calibration)
        {
            if (raw is not { Rows: > 0, Cols: > 0, Bpp: 16, Channels: 3 })
                return null;

            long pixelCount = (long)raw.Rows * raw.Cols;
            if (pixelCount > long.MaxValue / (3 * sizeof(ushort)))
                return null;

            long planeBytes = pixelCount * sizeof(ushort);
            long imageBytes = planeBytes * 3;
            try
            {
                if (ReadRawExportPayloadLength(input, index, raw.Version) != imageBytes)
                    return null;

                return ReadRawExportMat(input, raw, planeBytes, imageBytes, calibration, CancellationToken.None);
            }
            catch (EndOfStreamException)
            {
                return null;
            }
        }

        private static unsafe Mat ReadRawExportMat(Stream input, CVCIEFile raw, long planeBytes, long imageBytes,
            ColorCalibrationSnapshot? calibration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Mat? image = new(raw.Rows, raw.Cols, MatType.MakeType(raw.Depth, raw.Channels));
            try
            {
                if (!image.IsContinuous() || image.Data == IntPtr.Zero || checked(image.Step() * raw.Rows) != imageBytes)
                    throw new InvalidDataException("CVRAW 像素布局与目标图像缓冲区不一致。");
                // Only the current read needs to fit in a Span. The Mat owns the full native buffer.
                for (long offset = 0; offset < imageBytes;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(1024 * 1024, imageBytes - offset);
                    input.ReadExactly(new Span<byte>((byte*)image.Data + offset, count));
                    offset += count;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (calibration is { InterleavedBgr: false } && raw.Channels == 3)
                    return CreatePlanarBgrMat(raw, image.Data, planeBytes);

                Mat result = image;
                image = null;
                return result;
            }
            finally { image?.Dispose(); }
        }

        public static int SaveToTif(VExportCIE export)
        {
            try
            {
                return SaveToTifCore(export);
            }
            catch (Exception ex)
            {
                Log.Error("导出 CIE 图像失败。", ex);
                return -1;
            }
        }

        internal static void SaveToTifOrThrow(VExportCIE export)
        {
            SaveToTifCore(export);
        }

        internal static string ResolveSaveDirectory(string? savePath, string filePath)
        {
            string? candidate = savePath?.Trim();
            if (string.IsNullOrWhiteSpace(candidate) && !string.IsNullOrWhiteSpace(filePath))
                candidate = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrWhiteSpace(candidate))
                candidate = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(candidate))
                throw new InvalidOperationException("No export directory is available.");

            string fullPath = Path.GetFullPath(candidate);
            Directory.CreateDirectory(fullPath);
            return fullPath;
        }

        private static int SaveToTifCore(VExportCIE export)
        {
            ArgumentNullException.ThrowIfNull(export);
            string fileName = export.FilePath;
            string savePath = ResolveSaveDirectory(export.SavePath, fileName);
            string name = export.Name?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("The export file name cannot be empty.");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException($"The export file name contains invalid characters: {name}");

            LocalCameraPreview? capturedRaw = export.capturedRaw;
            using Stream? input = capturedRaw == null ? CVFileReadCache.OpenRead(fileName, populateCache: false) : null;
            CVCIEFile cvcie;
            int index = 0;
            if (input != null) index = ReadExportHeader(input, fileName, out cvcie);
            else cvcie = capturedRaw!.CreateExportHeader();
            using var headerLifetime = cvcie;
            if (index < 0)
                throw new InvalidDataException($"Unable to read the CIE file header: {fileName}");

            CVType fileType = cvcie.FileExtType;
            IReadOnlyDictionary<string, CVFileProperty> properties = capturedRaw?.CreateExportProperties()
                ?? (fileType == CVType.Raw ? ReadExportProperties(input!) : EmptyProperties);
            ColorCalibrationSnapshot? recordedCalibration = ReadCalibration(properties, cvcie);
            ColorCalibrationSnapshot? calibration = recordedCalibration?.CanReplay == true ? recordedCalibration : null;
            int measurementChannels = fileType == CVType.CIE ? cvcie.Channels : calibration?.Channels ?? 0;
            bool exportX = measurementChannels == 3 && export.IsExportChannelX;
            bool exportY = measurementChannels is 1 or 3 && export.IsExportChannelY;
            bool exportZ = measurementChannels == 3 && export.IsExportChannelZ;
            int selectedMeasurementCount = (exportX ? 1 : 0) + (exportY ? 1 : 0) + (exportZ ? 1 : 0);
            if (selectedMeasurementCount > 0 && !export.IsTiff)
                throw new NotSupportedException("Measurement channels require TIFF. Select TIFF or clear the CIE channels to export only the original image.");

            bool exportSource = export.IsExportSrc && fileType is CVType.Raw or CVType.Src;
            bool includeImageSuffix = selectedMeasurementCount + (exportSource ? 1 : 0) > 1;

            Mat src;
            int exportedCount = 0;
            void SaveImage(Mat image, string suffix, CVCIEFile parameterSource, string exportedChannel,
                IReadOnlyDictionary<string, CVFileProperty>? associatedProperties = null, ColorCalibrationSnapshot? associatedCalibration = null)
            {
                string outputFileName = name + (includeImageSuffix ? suffix : string.Empty) + GetFileExtension(export.ExportImageFormat);
                ColorVisionTiffParameters parameters = CreateTiffParameters(parameterSource, exportedChannel, associatedProperties ?? properties);
                ColorCalibrationSnapshot? sourceCalibration = associatedProperties == null ? recordedCalibration : associatedCalibration;
                parameters.PixelRole = exportedChannel == "Src" ? "calibration-input" : "xyz-channel";
                parameters.MeasurementChannel = exportedChannel == "Src" ? null : exportedChannel;
                if (sourceCalibration != null)
                {
                    parameters.CalibrationSummary = sourceCalibration.ToSummary();
                    parameters.Calibration = JToken.FromObject(exportedChannel == "Src"
                        ? sourceCalibration with { InterleavedBgr = true } : sourceCalibration);
                    parameters.Exposure = (float[])sourceCalibration.Exposure.Clone();
                }
                SaveTo(export, image, Path.Combine(savePath, outputFileName), parameters);
                exportedCount++;
            }

            switch (cvcie.FileExtType)
            {
                case CVType.Raw:
                case CVType.Src:
                    if (!exportSource && selectedMeasurementCount == 0) break;
                    if (input != null && fileType == CVType.Raw && exportSource && selectedMeasurementCount == 0
                        && (export.IsPng || (long)cvcie.Rows * cvcie.Cols > Array.MaxLength / (3 * sizeof(ushort)))
                        && TryReadExactRgb48Source(input, index, cvcie, recordedCalibration) is Mat rawSource)
                    {
                        using (rawSource)
                        {
                            input.Dispose();
                            SaveImage(rawSource, "_Src", cvcie, "Src");
                        }
                        break;
                    }
                    if (input == null)
                    {
                        cvcie.Data = capturedRaw!.CopyExportPixels();
                    }
                    else
                    {
                        if (!CVFileUtil.ReadCIEFileData(input, cvcie, index))
                            throw new InvalidDataException($"Unable to read the CIE image data: {fileName}");
                        if (fileType == CVType.Src) properties = ReadExportProperties(input);
                        input.Dispose(); // Encoding uses only the captured data and never needs to lock the input.
                    }
                    if (exportSource)
                    {
                        using (src = CreateSourceMat(cvcie, recordedCalibration))
                        {
                            SaveImage(src, "_Src", cvcie, "Src");
                        }
                    }
                    if (calibration != null && selectedMeasurementCount > 0)
                    {
                        using RawColorMeasurementSource colorSource = new(cvcie, calibration);
                        using CVCIEFile channelFile = new()
                        {
                            FileExtType = CVType.Raw, FilePath = fileName, Version = cvcie.Version,
                            Rows = cvcie.Rows, Cols = cvcie.Cols, Bpp = 32, Channels = cvcie.Channels,
                            Gain = cvcie.Gain, Exp = calibration.Exposure, NDPort = cvcie.NDPort,
                        };
                        int channelPixels = GetSingleChannelByteCount(channelFile) / sizeof(float);
                        using Mat channelImage = new(cvcie.Rows, cvcie.Cols, MatType.CV_32FC1);
                        Span<float> plane;
                        unsafe { plane = new Span<float>((void*)channelImage.Data, channelPixels); }
                        for (int channel = 0; channel < calibration.Channels; channel++)
                        {
                            string channelName = calibration.Channels == 1 ? "Y" : channel == 0 ? "X" : channel == 1 ? "Y" : "Z";
                            bool selected = channelName == "X" ? exportX : channelName == "Y" ? exportY : exportZ;
                            if (!selected) continue;
                            colorSource.CopyChannelTo(channel, plane);
                            SaveImage(channelImage, "_" + channelName, channelFile, channelName);
                        }
                    }
                    break;
                case CVType.CIE:
                    if (export.IsExportSrc && ResolveAssociatedSourcePath(fileName, cvcie.SrcFileName) is { } associatedSourcePath)
                    {
                        using CVCIEFile? cvraw = ReadExportSource(associatedSourcePath, out var sourceProperties, CancellationToken.None);
                        if (cvraw != null)
                        {
                            includeImageSuffix = selectedMeasurementCount > 0;
                            ColorCalibrationSnapshot? sourceCalibration = ReadCalibration(sourceProperties, cvraw);
                            using (src = CreateSourceMat(cvraw, sourceCalibration))
                                SaveImage(src, "_Src", cvraw, "Src", sourceProperties, sourceCalibration);
                        }
                    }
                    if (selectedMeasurementCount > 0 && CvcieDiskPixels.TryLocate((FileStream)input!, cvcie, index, out long declaredLength) is { } pixels)
                    {
                        long planeBytes = GetPlaneByteLength(cvcie);
                        long imageBytes = checked(planeBytes * cvcie.Channels);
                        if (declaredLength < imageBytes)
                            throw new InvalidDataException($"CIE data length is insufficient for the complete image: {fileName}");

                        properties = ReadExportProperties(input!);
                        const int minimumMappedPlaneBytes = 64 * 1024 * 1024;
                        using var mapped = cvcie.Bpp == 32 && planeBytes >= minimumMappedPlaneBytes && Environment.Is64BitProcess
                            && export.TiffCompression is DefaultTiffCompression or ZipTiffCompression
                            ? pixels.TryMapFixedVolume(imageBytes) : null;
                        MatType channelType = MatType.MakeType(cvcie.Depth, 1);
                        using Mat? channelImage = mapped == null ? new(cvcie.Rows, cvcie.Cols, channelType) : null;
                        if (channelImage != null && (!channelImage.IsContinuous() || channelImage.Data == IntPtr.Zero
                            || checked(channelImage.Step() * cvcie.Rows) != planeBytes))
                            throw new InvalidDataException("CVCIE 像素布局与目标图像缓冲区不一致。");
                        for (int channel = 0; channel < cvcie.Channels; channel++)
                        {
                            string channelName = cvcie.Channels == 1 ? "Y" : channel == 0 ? "X" : channel == 1 ? "Y" : "Z";
                            bool selected = channelName == "X" ? exportX : channelName == "Y" ? exportY : exportZ;
                            if (!selected) continue;
                            if (mapped != null)
                            {
                                // The TIFF encoder and pixel hash borrow the same read-only plane.
                                // Keep the validated file view held through both operations.
                                IntPtr address;
                                unsafe { address = (IntPtr)((byte*)mapped.Pointer + channel * planeBytes); }
                                using Mat view = Mat.FromPixelData(cvcie.Rows, cvcie.Cols, channelType, address);
                                SaveImage(view, "_" + channelName, cvcie, channelName);
                            }
                            else
                            {
                                for (long offset = 0; offset < planeBytes;)
                                {
                                    int count = (int)Math.Min(1024 * 1024, planeBytes - offset);
                                    unsafe
                                    {
                                        pixels.ReadExactly(new Span<byte>((byte*)channelImage!.Data + offset, count),
                                            channel * planeBytes + offset, CancellationToken.None);
                                    }
                                    offset += count;
                                }
                                SaveImage(channelImage!, "_" + channelName, cvcie, channelName);
                            }
                        }
                    }
                    break;
                case CVType.Calibration:
                    break;
                case CVType.Tif:
                    break;
                default:
                    break;
            }
            if (exportedCount == 0)
                throw new InvalidOperationException("No image channel was selected for export.");
            return 0;
        }

        public VExportCIE(string filePath)
            : this(filePath, MruPathService.CreateLocal("recent-image-export-locations.json"))
        {
        }

        internal VExportCIE(LocalCameraPreview capture, MruPathService? recentExportLocations = null)
            : this(capture.RawFilePath, recentExportLocations ?? MruPathService.CreateLocal("recent-image-export-locations.json"), capture)
        {
        }

        internal VExportCIE(string filePath, MruPathService recentExportLocations) : this(filePath, recentExportLocations, null)
        {
        }

        private VExportCIE(string filePath, MruPathService recentExportLocations, LocalCameraPreview? capture)
        {
            if (capture == null) ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            ArgumentNullException.ThrowIfNull(recentExportLocations);
            capturedRaw = capture;
            RecentExportLocations = recentExportLocations;
            FilePath = filePath;
            FileExtType = capture != null ? CVType.Raw : GetExportFileType(filePath);
            if (capture != null)
            {
                _CVCIEFile = capture.CreateExportHeader();
                IsCanExportSrc = true;
                HasCieChannels = ReadCalibration(capture.CreateExportProperties(), _CVCIEFile)?.CanReplay == true;
            }
            else if (FileExtType == CVType.CIE)
            {
                IsExportChannelX = true;
                IsExportChannelY = true;
                IsExportChannelZ = true;

                if (CVFileUtil.ReadCIEFileHeader(filePath, out CVCIEFile cVCIEFile) > 0)
                {
                    string? associatedSourcePath = ResolveAssociatedSourcePath(filePath, cVCIEFile.SrcFileName);
                    if (associatedSourcePath != null)
                    {
                        IsCanExportSrc = CVFileUtil.ReadCIEFileHeader(associatedSourcePath, out _) > 0;
                    }
                }
                _CVCIEFile = cVCIEFile;
                HasCieChannels = true;

            }
            else if (FileExtType is CVType.Raw or CVType.Src)
            {
                _CVCIEFile = new CVCIEFile { FileExtType = FileExtType };
                try
                {
                    using Stream input = CVFileReadCache.OpenRead(filePath, populateCache: false);
                    IsCanExportSrc = ReadExportHeader(input, filePath, out _CVCIEFile) > 0;
                    HasCieChannels = IsCanExportSrc && FileExtType == CVType.Raw && ReadCalibration(ReadExportProperties(input), _CVCIEFile)?.CanReplay == true;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Log.Warn("Unable to read image export options.", ex);
                }
            }

            if (FileExtType is CVType.Raw or CVType.Src)
            {
                IsExportChannelX = IsExportChannelZ = HasCieChannels && Channels == 3;
                IsExportChannelY = HasCieChannels;
                IsChannelOne = CVCIEFile.Channels == 0;
            }
            RefreshRecentExportLocations();
            if (RecentImageSaveList.Count == 0)
            {
                string defaultPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!Directory.Exists(defaultPath) && !string.IsNullOrWhiteSpace(filePath))
                    defaultPath = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? defaultPath;
                SavePath = defaultPath;
                RememberExportLocation(defaultPath);
            }
            else
            {
                SavePath = RecentImageSaveList[0];
            }

            Name = string.IsNullOrWhiteSpace(FilePath) ? SourceDisplayName : Path.GetFileNameWithoutExtension(FilePath);
        }

        internal void PrepareForInteractiveExport()
        {
            if (IsTiff)
            {
                if (TiffCompression != DefaultTiffCompression && TiffCompression != ZipTiffCompression)
                    TiffCompression = DefaultTiffCompression;
                return;
            }

            if (IsPng)
                PngCompressionLevel = AutomaticPngCompressionLevel;
            else if (IsJpeg)
                JpegQuality = DefaultJpegQuality;
        }



        public string CoverFilePath { get; set; }


        public int Rows { get => _CVCIEFile.Rows; }
        public int Cols { get => _CVCIEFile.Cols; }
        public int Channels { get => _CVCIEFile.Channels; }
        public int Bpp { get => _CVCIEFile.Bpp; }
        public float Gain { get => _CVCIEFile.Gain; }
        public float[] Exp { get => _CVCIEFile.Exp; }

        public string FileKindName => FileExtType switch
        {
            CVType.Raw => "CVRAW",
            CVType.Src => "CVSRC",
            CVType.CIE => "CVCIE",
            _ => FileExtType.ToString().ToUpperInvariant(),
        };

        public bool HasCieChannels { get; }

        public IReadOnlyDictionary<string, ImageFormat> AvailableImageFormats => IsCVCIE
            ? CvcieExportImageFormats
            : CvRawExportImageFormats;

        public bool IsCieThreeChannel => HasCieChannels && Channels >= 3;

        public string ExportFormatHint => IsTiff
            ? $"TIFF · {Bpp}-bit{(IsCVRaw && HasCieChannels ? " / CIE 32-bit" : string.Empty)} · LZW / ZIP"
            : IsPng
                ? $"PNG · Auto · {(Bpp is 8 or 16 ? $"{Bpp}-bit" : "8-bit")} · XYZ: TIFF"
                : "JPEG · Quality 100 · 8-bit";

        public ImageFormat ExportImageFormat
        {
            get => _ExportImageFormat;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                if (_ExportImageFormat.Guid == value.Guid)
                    return;
                _ExportImageFormat = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsTiff));
                OnPropertyChanged(nameof(IsPng));
                OnPropertyChanged(nameof(IsJpeg));
                OnPropertyChanged(nameof(Compression));
                OnPropertyChanged(nameof(ExportFormatHint));
            }
        }
        private ImageFormat _ExportImageFormat = ImageFormat.Tiff;

        public bool IsTiff => IsFormat(ExportImageFormat, ImageFormat.Tiff);
        public bool IsPng => IsFormat(ExportImageFormat, ImageFormat.Png);
        public bool IsJpeg => IsFormat(ExportImageFormat, ImageFormat.Jpeg);

        public CVCIEFile CVCIEFile { get => _CVCIEFile; }
        private CVCIEFile _CVCIEFile;

        public MruPathService RecentExportLocations { get; }

        public ObservableCollection<string> RecentImageSaveList { get; } = new();

        public void RememberExportLocation(string path)
        {
            if (!RecentExportLocations.Touch(path))
                return;
            RefreshRecentExportLocations();
            SavePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }

        private void RefreshRecentExportLocations()
        {
            RecentImageSaveList.Clear();
            foreach (MruPathEntry entry in RecentExportLocations.Items)
            {
                if (Directory.Exists(entry.Path))
                    RecentImageSaveList.Add(entry.Path);
            }
        }


        public bool IsCVRaw { get => FileExtType == CVType.Raw; }

        public bool IsCVCIE { get => FileExtType == CVType.CIE; }

        public bool IsChannelOne { get; set; }


        public string FilePath { get => _FilePath; set { _FilePath = value; OnPropertyChanged(); OnPropertyChanged(nameof(SourceDisplayName)); } }
        private string _FilePath;

        public string Name { get => _Name; set { _Name = value; OnPropertyChanged(); } }
        private string _Name;

        public string SavePath { get => _SavePath; set { _SavePath = value; OnPropertyChanged(); } }
        private string _SavePath;

        public CVType FileExtType { get => _FileExtType; set { _FileExtType = value; OnPropertyChanged(); } }
        private CVType _FileExtType;

        public int Compression
        {
            get => IsPng ? PngCompressionLevel : IsJpeg ? JpegQuality : TiffCompression;
            set
            {
                if (IsPng)
                    PngCompressionLevel = value;
                else if (IsJpeg)
                    JpegQuality = value;
                else
                    TiffCompression = value;
            }
        }

        public int TiffCompression
        {
            get => _TiffCompression;
            set
            {
                _TiffCompression = value == 0 ? DefaultTiffCompression : value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Compression));
            }
        }
        private int _TiffCompression = DefaultTiffCompression;

        public int PngCompressionLevel
        {
            get => _PngCompressionLevel;
            set
            {
                _PngCompressionLevel = Math.Clamp(value, AutomaticPngCompressionLevel, 9);
                OnPropertyChanged();
                OnPropertyChanged(nameof(Compression));
            }
        }
        private int _PngCompressionLevel = DefaultPngCompressionLevel;

        public int JpegQuality
        {
            get => _JpegQuality;
            set
            {
                _JpegQuality = Math.Clamp(value, 0, 100);
                OnPropertyChanged();
                OnPropertyChanged(nameof(Compression));
            }
        }
        private int _JpegQuality = DefaultJpegQuality;

        public bool IsExportChannelX { get => _IsExportChannelX; set { _IsExportChannelX = value; OnPropertyChanged(); } }
        private bool _IsExportChannelX;

        public bool IsExportChannelY { get => _IsExportChannelY; set { _IsExportChannelY = value; OnPropertyChanged(); } }
        private bool _IsExportChannelY;

        public bool IsExportChannelZ { get => _IsExportChannelZ; set { _IsExportChannelZ = value; OnPropertyChanged(); } }
        private bool _IsExportChannelZ;

        public bool IsCanExportSrc { get; set; }

        public bool IsExportSrc { get => _IsExportSrc; set { _IsExportSrc = value; OnPropertyChanged(); } }
        private bool _IsExportSrc = true;
        public bool IsExportChannelR { get => _IsExportChannelR; set { _IsExportChannelR = value; OnPropertyChanged(); } }
        private bool _IsExportChannelR;

        public bool IsExportChannelG { get => _IsExportChannelG; set { _IsExportChannelG = value; OnPropertyChanged(); } }
        private bool _IsExportChannelG;

        public bool IsExportChannelB { get => _IsExportChannelB; set { _IsExportChannelB = value; OnPropertyChanged(); } }
        private bool _IsExportChannelB;
    }
}
