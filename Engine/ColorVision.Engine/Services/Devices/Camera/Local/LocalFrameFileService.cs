using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.Media;
using ColorVision.FileIO;
using ColorVision.ImageEditor.Tif;
using FlowEngineLib.Algorithm;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Services.Devices.Camera.Local
{
    internal static class LocalFrameFileService
    {
        private const int CopyBufferSize = 1024 * 1024;
        private const int ParallelMirrorMinimumBytes = 64 * 1024 * 1024;
        private static readonly object CapturePathSync = new();
        private static readonly HashSet<string> CapturePaths = new(StringComparer.OrdinalIgnoreCase);
        private static string? capturePathTimestamp;

        internal static void SaveColorParametersToInput(LocalFlowFrame frame)
        {
            if (frame.ColorCalibration is not ColorCalibrationSnapshot snapshot) return;
            bool canReplay = !string.IsNullOrWhiteSpace(frame.CvRawFilePath);
            // A transform calculated from promoted pixels cannot describe the original 8-bit file.
            if (!canReplay && frame.Metadata.SourceFileBpp != 0 && frame.Metadata.SourceFileBpp != snapshot.RawBpp) return;
            string rawPath = canReplay ? frame.CvRawFilePath : frame.Metadata.SourceFilePath;
            if (!string.Equals(Path.GetExtension(rawPath), ".cvraw", StringComparison.OrdinalIgnoreCase)
                || (!CVFileReadCache.GetCachedLength(rawPath).HasValue && !File.Exists(rawPath))) return;

            CVImageFlipMode? savedRawFlip = null;
            if (canReplay && frame.SavedRawFlipApplied is bool flipApplied)
                savedRawFlip = flipApplied ? frame.Metadata.FlipMode : CVImageFlipMode.None;

            FlowNodeTiming.Run("SaveColorParameters", () => snapshot.UpdateRawFile(rawPath, canReplay && snapshot.CanReplay, savedRawFlip));
        }

        public static LocalFlowFrame Load(string filePath, float[]? exposureOverride = null, float? gainOverride = null)
        {
            if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("图像文件路径为空。", nameof(filePath));
            string fullPath = Path.GetFullPath(filePath);
            if (!CVFileReadCache.GetCachedLength(fullPath).HasValue && !File.Exists(fullPath)) throw new FileNotFoundException("图像文件不存在。", fullPath);

            using Stream source = CVFileReadCache.OpenRead(fullPath, populateCache: false);
            int dataOffset;
            CVCIEFile fileInfo;
            using (var stage = FlowNodeTiming.Measure("ReadImageHeader"))
            {
                dataOffset = CVFileUtil.ReadCIEFileHeader(source, out fileInfo);
                stage?.Complete();
            }
            using (fileInfo)
            {
                DateTime captureTime = source is FileStream disk ? File.GetLastWriteTime(disk.SafeFileHandle) : DateTime.Now;
                if (dataOffset > 0)
                {
                    return FlowNodeTiming.Run("ReadImageData", () =>
                    {
                        // Preserve cold CVRAW caching without caching non-ColorVision files during format detection.
                        if (source is not FileStream || !CVFileReadCache.IsEnabled || !string.Equals(Path.GetExtension(fullPath), ".cvraw", StringComparison.OrdinalIgnoreCase))
                            return LoadColorVisionFile(fullPath, source, fileInfo, dataOffset, captureTime, exposureOverride, gainOverride);

                        using Stream cached = CVFileReadCache.OpenRead(fullPath);
                        if (cached is FileStream)
                            return LoadColorVisionFile(fullPath, source, fileInfo, dataOffset, captureTime, exposureOverride, gainOverride);
                        // Another writer may have published a memory-only snapshot since the disk probe.
                        int cachedOffset = CVFileUtil.ReadCIEFileHeader(cached, out CVCIEFile cachedHeader);
                        using (cachedHeader)
                        {
                            if (cachedOffset <= 0) throw new InvalidDataException("图像文件头无效。");
                            return LoadColorVisionFile(fullPath, cached, cachedHeader, cachedOffset, captureTime, exposureOverride, gainOverride);
                        }
                    });
                }

                source.Position = 0;
                return FlowNodeTiming.Run("DecodeImage", () => LoadBitmap(fullPath, source, captureTime, exposureOverride, gainOverride));
            }
        }

        public static string CreateCapturePath(string basePath, string deviceCode, LocalFrameMetadata? metadata = null)
        {
            string root = string.IsNullOrWhiteSpace(basePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ColorVision")
                : basePath;
            string safeDeviceCode = string.IsNullOrWhiteSpace(deviceCode) ? "CameraLocal" : deviceCode;
            string templateName = string.Empty;
            if (metadata?.IsMirrorReady == true && !string.IsNullOrWhiteSpace(metadata.CalibrationTemplate))
            {
                templateName = metadata.CalibrationTemplate.Trim();
                foreach (char invalid in Path.GetInvalidFileNameChars()) templateName = templateName.Replace(invalid, '_');
            }
            lock (CapturePathSync)
            {
                DateTime captureTime = DateTime.Now;
                string timestamp = captureTime.ToString("yyyyMMdd_HHmmss_fff");
                string directory = Path.Combine(root, safeDeviceCode, "Data", captureTime.ToString("yyyy-MM-dd"));
                // Reserve this millisecond's paths before callers save their database records and files.
                if (timestamp != capturePathTimestamp)
                {
                    CapturePaths.Clear();
                    capturePathTimestamp = timestamp;
                }
                for (int sequence = 1; ; sequence = checked(sequence + 1))
                {
                    string duplicateSuffix = sequence == 1 ? string.Empty : "_" + sequence;
                    int maximumTemplateLength = 255 - timestamp.Length - duplicateSuffix.Length - "_.cvraw".Length;
                    string templateSuffix = templateName.Length == 0 ? string.Empty : "_" + templateName[..Math.Min(templateName.Length, maximumTemplateLength)];
                    string path = Path.Combine(directory, timestamp + templateSuffix + duplicateSuffix + ".cvraw");
                    if (!File.Exists(path) && !CVFileReadCache.GetCachedLength(path).HasValue && CapturePaths.Add(Path.GetFullPath(path))) return path;
                }
            }
        }

        public static void SaveCapture(LocalFlowFrame frame, string rawPath, CVFileSaveMode saveMode = CVFileSaveMode.Synchronous)
        {
            using var saveStage = FlowNodeTiming.Measure("SaveImage");
            using LocalFlowFrameLease lease = frame.Acquire();
            if (lease.Metadata.IsMirrorReady && !lease.IsFlipApplied)
                throw new InvalidOperationException("The primary frame cannot be saved before its mirror operation completes.");
            if (saveMode != CVFileSaveMode.MemoryOnly) Directory.CreateDirectory(Path.GetDirectoryName(rawPath)!);
            if (lease.HasRaw)
            {
                if (lease.IsBufferFlipFailed(LocalFrameBufferKind.CvRaw))
                {
                    throw new InvalidOperationException("The RAW mirror operation failed; the frame cannot be saved safely.");
                }
                // Calibrated files are measured directly by viewers and mapped readers, so their pixels
                // use result coordinates. Record the physical flip for later sensor-coordinate stages.
                bool mirrorForReplay = lease.ColorCalibration?.CanReplay == true && !lease.IsRawFlipApplied;
                using LocalFlowFrame? mirrored = mirrorForReplay ? LocalFlowFrame.Allocate(lease.Metadata, lease.RawLength, 0) : null;
                using LocalFlowFrameLease? copy = mirrored?.Acquire();
                if (copy != null) CopyMirroredRaw(lease, copy.RawPointer);
                bool storedFlipApplied = lease.IsRawFlipApplied || mirrorForReplay;
                using CVCIEFile rawFile = CreateRawHeader(lease.Metadata, lease.Metadata.Exposure);
                ColorCalibrationSnapshot? stored = lease.ColorCalibration;
                if (stored != null)
                    stored = stored with { AppliedRawFlip = storedFlipApplied ? lease.Metadata.FlipMode : CVImageFlipMode.None };
                var properties = CreateRawProperties(lease.Metadata, stored, lease.CalibrationProvenance);
                FlowNodeTiming.Run("WriteRawFile", () =>
                {
                    if (!CVFileUtil.WriteCVRaw(
                        rawPath,
                        rawFile,
                        copy?.RawPointer ?? lease.RawPointer,
                        lease.RawLength,
                        saveMode,
                        properties))
                    {
                        throw new IOException($"保存 CVRAW 失败：{rawPath}");
                    }
                });
                frame.CvRawFilePath = rawPath;
                frame.SavedRawFlipApplied = storedFlipApplied;
            }
            saveStage?.Complete();
        }

        internal static CVCIEFile CreateRawHeader(LocalFrameMetadata metadata, float[] exposure)
        {
            float[] fileExposure = new float[metadata.Channels];
            Array.Copy(exposure, fileExposure, Math.Min(exposure.Length, fileExposure.Length));
            return new CVCIEFile
            {
                Version = 1, FileExtType = CVType.Raw, Rows = metadata.Height, Cols = metadata.Width,
                Bpp = metadata.SourceBpp, Channels = metadata.Channels, Gain = metadata.Gain,
                Exp = fileExposure, SrcFileName = string.Empty, Data = Array.Empty<byte>()
            };
        }

        internal static IReadOnlyDictionary<string, CVFileProperty> CreateRawProperties(LocalFrameMetadata metadata,
            ColorCalibrationSnapshot? calibration, ImageCalibrationSummary? provenance)
        {
            Dictionary<string, CVFileProperty> properties = calibration?.CreateProperties(calibration.CanReplay) ?? new();
            if (metadata.Acquisition != null)
                properties.Add(CameraFileMetadata.AcquisitionKind, CameraFileMetadata.CreateProperty(metadata.Acquisition));
            if (calibration == null && provenance != null)
                properties.Add(CameraFileMetadata.ProvenanceKind, CameraFileMetadata.CreateProperty(provenance));
            return properties;
        }

        private static unsafe void CopyMirroredRaw(LocalFlowFrameLease source, IntPtr destination)
        {
            LocalFrameMetadata metadata = source.Metadata;
            if (source.RawLength >= ParallelMirrorMinimumBytes && metadata.Height >= 8 && Environment.ProcessorCount > 1)
            {
                LocalFrameMirrorService.FlipRaw(source.RawPointer, source.RawLength, metadata.Width, metadata.Height,
                    metadata.SourceBpp, metadata.Channels, metadata.FlipMode, destination);
                return;
            }

            Buffer.MemoryCopy((void*)source.RawPointer, (void*)destination, source.RawLength, source.RawLength);
            LocalFrameMirrorService.FlipRaw(destination, source.RawLength, metadata.Width, metadata.Height,
                metadata.SourceBpp, metadata.Channels, metadata.FlipMode);
        }

        private static LocalFlowFrame LoadColorVisionFile(
            string filePath,
            Stream stream,
            CVCIEFile fileInfo,
            int dataOffset,
            DateTime captureTime,
            float[]? exposureOverride,
            float? gainOverride)
        {
            using BinaryReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
            stream.Position = dataOffset;
            long dataLength = fileInfo.Version == 2 ? reader.ReadInt64() : reader.ReadInt32();
            if (dataLength <= 0 || dataLength > int.MaxValue || dataLength > stream.Length - stream.Position
                || fileInfo.Cols <= 0 || fileInfo.Rows <= 0 || fileInfo.Channels is <= 0 or > 16
                || fileInfo.Bpp is not (8 or 16 or 32 or 64))
                throw new InvalidDataException($"图像文件数据长度无效：{dataLength}");
            int bytesPerPixel = fileInfo.Channels * (fileInfo.Bpp / 8);
            if (dataLength % bytesPerPixel != 0 || dataLength / bytesPerPixel != (long)fileInfo.Cols * fileInfo.Rows)
                throw new InvalidDataException("图像文件数据长度与像素布局不匹配。");

            bool isCie = string.Equals(Path.GetExtension(filePath), ".cvcie", StringComparison.OrdinalIgnoreCase);
            fileInfo.FileExtType = isCie ? CVType.CIE : CVType.Raw;
            var properties = CameraFileMetadata.ReadOptionalProperties(stream);
            ColorCalibrationSnapshot? snapshot = !isCie && properties != null
                ? ColorCalibrationSnapshot.ReadOptionalRaw(filePath, properties, new(fileInfo.Cols, fileInfo.Rows, fileInfo.Bpp, fileInfo.Channels))
                : null;
            bool planarRgb = snapshot is { Channels: 3, InterleavedBgr: false };
            int frameLength = (int)dataLength;
            var records = CameraFileMetadata.Read(properties);
            LocalFrameMetadata metadata = new()
            {
                Width = fileInfo.Cols,
                Height = fileInfo.Rows,
                SourceBpp = isCie ? 0 : fileInfo.Bpp,
                CieBpp = isCie ? fileInfo.Bpp : 32,
                Channels = fileInfo.Channels,
                Gain = gainOverride ?? fileInfo.Gain,
                Exposure = CloneExposure(exposureOverride ?? fileInfo.Exp),
                SourceFilePath = filePath,
                CalibrationTemplate = snapshot?.Template ?? string.Empty,
                FlipMode = snapshot?.AppliedRawFlip ?? CVImageFlipMode.None,
                IsMirrorReady = snapshot?.CanReplay == true,
                CaptureTime = captureTime,
                Acquisition = records.Acquisition,
                PrimaryBufferKind = isCie ? LocalFrameBufferKind.CvCie : LocalFrameBufferKind.CvRaw
            };
            LocalFlowFrame frame = LocalFlowFrame.Allocate(metadata, isCie ? 0 : frameLength, isCie ? frameLength : 0);
            frame.CalibrationProvenance = records.Provenance;
            try
            {
                using LocalFlowFrameLease lease = frame.Acquire();
                FlowNodeTiming.Run("ReadImageBuffer", () =>
                {
                    if (!planarRgb)
                        CopyStreamToPointer(stream, isCie ? lease.CiePointer : lease.RawPointer, (int)dataLength);
                    else if (fileInfo.Bpp == 8)
                        ReadPlanarRgbAsBgr<byte>(stream, lease.RawPointer, fileInfo.Cols * fileInfo.Rows);
                    else
                        ReadPlanarRgbAsBgr<ushort>(stream, lease.RawPointer, fileInfo.Cols * fileInfo.Rows);
                });
                if (isCie) frame.CvCieFilePath = filePath;
                else
                {
                    frame.CvRawFilePath = filePath;
                    if (metadata.FlipMode != CVImageFlipMode.None) frame.MarkPrimaryBufferFlipApplied();
                    frame.ColorCalibration = planarRgb ? snapshot! with { InterleavedBgr = true } : snapshot;
                }
                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        private static LocalFlowFrame LoadBitmap(string filePath, Stream stream, DateTime captureTime,
            float[]? exposureOverride, float? gainOverride)
        {
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapFrame bitmapFrame = decoder.Frames[0];
            BitmapSource source = bitmapFrame;
            ColorVisionTiffParameters? bound = null;
            ColorCalibrationSnapshot? snapshot = null;
            bool measuredY = false;
            if (decoder is TiffBitmapDecoder && ColorVisionTiffParameters.TryRead(bitmapFrame.Metadata as BitmapMetadata, out var record)
                && record != null && record.Schema == ColorVisionTiffParameters.CurrentSchema)
            {
                measuredY = record.PixelRole == "xyz-channel" && record.MeasurementChannel == "Y";
                if (measuredY || (record.PixelRole == "calibration-input" && record.Calibration != null))
                {
                    if (!CalibratedImageContentProvider.HasBindingLayout(record, source)
                        || record.PixelSha256 is not { Length: 64 }
                        || (measuredY && (record.PixelChannels != 1 || source.Format != PixelFormats.Gray32Float)))
                        throw new InvalidDataException("TIFF 亮度或校正记录与实际像素布局不匹配。");
                    if (!measuredY)
                    {
                        snapshot = record.Calibration!.ToObject<ColorCalibrationSnapshot>()
                            ?? throw new InvalidDataException("TIFF 缺少声明的 RAW 色度校正快照。");
                        snapshot.Validate();
                        if (snapshot.Width != source.PixelWidth || snapshot.Height != source.PixelHeight
                            || snapshot.Channels != record.PixelChannels || !CalibratedImageContentProvider.MatchesRawFormat(source.Format, snapshot))
                            throw new InvalidDataException("TIFF 内嵌 RAW 色度校正快照与实际像素不匹配。");
                    }
                    if (!string.Equals(ColorVisionPixelBinding.ComputeSha256(source), record.PixelSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("TIFF 像素摘要与亮度或校正记录不匹配。");
                    bound = record;
                }
            }

            int sourceBpp;
            int channels;
            bool swapRgb48 = false;
            if (measuredY)
            {
                sourceBpp = 32;
                channels = 1;
            }
            else if (source.Format == PixelFormats.Gray8)
            {
                sourceBpp = 8;
                channels = 1;
            }
            else if (source.Format == PixelFormats.Gray16)
            {
                sourceBpp = 16;
                channels = 1;
            }
            else if (source.Format == PixelFormats.Rgb48)
            {
                sourceBpp = 16;
                channels = 3;
                swapRgb48 = true;
            }
            else if (source.Format == PixelFormats.Bgr24)
            {
                sourceBpp = 8;
                channels = 3;
            }
            else if (source.Format.BitsPerPixel is 24 or 32)
            {
                source = new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);
                sourceBpp = 8;
                channels = 3;
            }
            else
            {
                throw new NotSupportedException($"本地校正仅支持 Gray8、Gray16、24/32 位彩色或 Rgb48 图像，当前格式：{source.Format}。");
            }

            int stride = checked(source.PixelWidth * (sourceBpp / 8) * channels);
            int length = checked(stride * source.PixelHeight);
            LocalFrameMetadata metadata = new()
            {
                Width = source.PixelWidth,
                Height = source.PixelHeight,
                SourceBpp = measuredY ? 0 : sourceBpp,
                Channels = channels,
                Gain = gainOverride ?? bound?.Gain ?? 1,
                Exposure = CloneExposure(exposureOverride ?? bound?.Exposure),
                SourceFilePath = filePath,
                Acquisition = bound?.Acquisition,
                CalibrationTemplate = snapshot?.Template ?? bound?.CalibrationSummary?.Template ?? string.Empty,
                FlipMode = snapshot?.AppliedRawFlip ?? CVImageFlipMode.None,
                IsMirrorReady = measuredY || snapshot?.CanReplay == true,
                CaptureTime = captureTime,
                PrimaryBufferKind = measuredY ? LocalFrameBufferKind.CvCie : LocalFrameBufferKind.CvRaw
            };
            LocalFlowFrame frame = LocalFlowFrame.Allocate(metadata, measuredY ? 0 : length, measuredY ? length : 0);
            try
            {
                using LocalFlowFrameLease lease = frame.Acquire();
                using var stage = FlowNodeTiming.Measure("DecodePixels");
                source.CopyPixels(Int32Rect.Empty, measuredY ? lease.CiePointer : lease.RawPointer, length, stride);
                if (swapRgb48)
                {
                    unsafe { SwapRgb48ToBgr48(new Span<byte>(lease.RawPointer.ToPointer(), length)); }
                }
                if (measuredY) frame.CvCieFilePath = filePath;
                if (snapshot != null)
                {
                    // WIC RGB48 is interleaved. The RAW buffer above uses the camera's BGR layout.
                    frame.ColorCalibration = snapshot with { InterleavedBgr = true };
                    frame.CvRawFilePath = filePath;
                    if (metadata.FlipMode != CVImageFlipMode.None) frame.MarkPrimaryBufferFlipApplied();
                }
                frame.CalibrationProvenance = bound?.CalibrationSummary;
                stage?.Complete();
                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        private static unsafe void ReadPlanarRgbAsBgr<T>(Stream stream, IntPtr pixels, int pixelCount) where T : unmanaged
        {
            Span<T> bgr = new(pixels.ToPointer(), checked(pixelCount * 3));
            T[] chunk = ArrayPool<T>.Shared.Rent(Math.Min(pixelCount, CopyBufferSize / sizeof(T)));
            try
            {
                // Read each source plane sequentially into bounded scratch storage.
                for (int channel = 2; channel >= 0; channel--)
                {
                    int output = channel;
                    for (int first = 0; first < pixelCount;)
                    {
                        Span<T> samples = chunk.AsSpan(0, Math.Min(chunk.Length, pixelCount - first));
                        stream.ReadExactly(MemoryMarshal.AsBytes(samples));
                        foreach (T sample in samples)
                        {
                            bgr[output] = sample;
                            output += 3;
                        }
                        first += samples.Length;
                    }
                }
            }
            finally
            {
                ArrayPool<T>.Shared.Return(chunk);
            }
        }

        internal static void SwapRgb48ToBgr48(Span<byte> pixels)
        {
            Span<ushort> samples = MemoryMarshal.Cast<byte, ushort>(pixels);
            for (int i = 0; i < samples.Length; i += 3)
            {
                (samples[i], samples[i + 2]) = (samples[i + 2], samples[i]);
            }
        }

        private static float[] CloneExposure(float[]? exposure)
            => exposure == null || exposure.Length == 0 ? Array.Empty<float>() : (float[])exposure.Clone();

        private static unsafe void CopyStreamToPointer(Stream stream, IntPtr destination, int length)
        {
            Span<byte> pixels = new(destination.ToPointer(), length);
            if (stream is FileStream)
            {
                while (pixels.Length > CopyBufferSize)
                {
                    stream.ReadExactly(pixels[..CopyBufferSize]);
                    pixels = pixels[CopyBufferSize..];
                }
            }
            stream.ReadExactly(pixels);
        }
    }
}
