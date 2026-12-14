using ColorVision.Core;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Tif;
using ColorVision.ImageEditor.Settings;
using System.Drawing.Imaging;
using cvColorVision;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

/// <summary>Protects persisted acquisition provenance independently of measurement and legacy payload readers.</summary>
public sealed class ImageAcquisitionMetadataTests
{
    [Theory]
    [InlineData(CVFileSaveMode.Synchronous)]
    [InlineData(CVFileSaveMode.MemoryOnly)]
    public void RejectedCaptureMetadataDoesNotReplaceThePreviousRawImage(CVFileSaveMode saveMode)
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-capture-replace-{Guid.NewGuid():N}.cvraw");
        bool previousCache = CVFileReadCache.IsEnabled;
        try
        {
            CVFileReadCache.Release();
            CVFileReadCache.IsEnabled = true;
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(3, 2, 16, 1);
            Assert.True(CVFileUtil.WriteCVRaw(path, raw, saveMode));
            CameraFileTestData.WriteAcquisition(path, new ImageAcquisitionRecord { NdPort = 17 });
            byte[] original = ReadBytes(path);
            using LocalFlowFrame frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = 3, Height = 2, SourceBpp = 16, Channels = 1, Exposure = [2],
                Acquisition = new ImageAcquisitionRecord { NdPort = 18 }
            }, raw.Data.Length, 0);
            using (LocalFlowFrameLease lease = frame.Acquire()) Marshal.Copy(raw.Data, 0, lease.RawPointer, raw.Data.Length);
            frame.ColorCalibration = new ColorCalibrationSnapshot { Width = 3, Height = 2, RawBpp = 16, Channels = 1, TransformKind = 2 };

            Assert.Throws<InvalidDataException>(() => LocalFrameFileService.SaveCapture(frame, path, saveMode));

            Assert.Equal(original, ReadBytes(path));
            if (saveMode == CVFileSaveMode.Synchronous) Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Empty(frame.CvRawFilePath);
        }
        finally
        {
            CVFileReadCache.Release();
            CVFileReadCache.IsEnabled = previousCache;
            File.Delete(path);
        }

        static byte[] ReadBytes(string path)
        {
            using Stream stream = CVFileReadCache.OpenRead(path);
            using MemoryStream bytes = new();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }
    }

    [Theory]
    [InlineData(CVFileSaveMode.Synchronous, false)]
    [InlineData(CVFileSaveMode.Synchronous, true)]
    [InlineData(CVFileSaveMode.MemoryOnly, true)]
    public void LocalFlowLoadBorrowsOneRawSnapshotForPixelsAndRecords(CVFileSaveMode saveMode, bool initiallyCached)
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-flow-snapshot-{Guid.NewGuid():N}.cvraw");
        bool previousCache = CVFileReadCache.IsEnabled;
        try
        {
            CVFileReadCache.Release();
            CVFileReadCache.IsEnabled = initiallyCached;
            const int width = 1025, height = 513;
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(width, height, 16, 1);
            Assert.True(CVFileUtil.WriteCVRaw(path, raw, saveMode));
            CameraFileTestData.WriteCalibration(path, new ColorCalibrationSnapshot
            {
                Width = width, Height = height, RawBpp = 16, Channels = 1, TransformKind = 2,
                Coefficients = [2, 0, 0, 0, 0, 0, 0, 0, 0], Exposure = [1, 1, 1], Template = "snapshot"
            }, canReplay: true);
            CameraFileTestData.WriteAcquisition(path, new ImageAcquisitionRecord { NdPort = 17 });
            CVFileReadCache.IsEnabled = true;
            Assert.Equal(initiallyCached, CVFileReadCache.GetCachedLength(path).HasValue);
            long before = CVFileReadCache.GetSnapshot().HitCount;

            using LocalFlowFrame frame = LocalFrameFileService.Load(path);

            Assert.Equal(initiallyCached ? 1 : 0, CVFileReadCache.GetSnapshot().HitCount - before);
            Assert.NotNull(CVFileReadCache.GetCachedLength(path));
            Assert.Equal("snapshot", frame.ColorCalibration?.Template);
            Assert.Equal(17, frame.Metadata.Acquisition?.NdPort);
            using LocalFlowFrameLease lease = frame.Acquire();
            Assert.Equal(raw.Data.Length, lease.RawLength);
            byte[] actual = new byte[lease.RawLength];
            Marshal.Copy(lease.RawPointer, actual, 0, actual.Length);
            Assert.Equal(raw.Data, actual);
            Assert.Equal(saveMode == CVFileSaveMode.Synchronous, File.Exists(path));
        }
        finally
        {
            CVFileReadCache.Release();
            CVFileReadCache.IsEnabled = previousCache;
            File.Delete(path);
        }
    }

    [Fact]
    public void BasicCalibrationProvenanceBelongsToSavedOutputAndDoesNotRelabelUnmodifiedInput()
    {
        string root = Path.Combine(Path.GetTempPath(), "cv-basic-provenance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string input = Path.Combine(root, "input.cvraw"), output = Path.Combine(root, "output.cvraw"), dark = Path.Combine(root, "dark.dat");
            File.WriteAllText(dark, """{"bpp":16,"Texp_x":1.0,"DarkNoiseRatio":2.0}""");
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(3, 2, 16, 1);
            Assert.True(CVFileUtil.WriteCVRaw(input, raw));
            byte[] original = File.ReadAllBytes(input);
            using LocalFlowFrame frame = LocalFrameFileService.Load(input);
            using LocalCalibrationCacheManager manager = new("basic-provenance");
            var plan = manager.Prepare([new("dark", CalibrationType.DarkNoise, "暗噪声", "dark.dat", dark)], "基础校正");
            plan.Apply(frame, CalibrationOutputMode.RawOnly);
            Assert.Null(frame.ColorCalibration);
            Assert.Equal(original, File.ReadAllBytes(input));
            LocalFrameFileService.SaveCapture(frame, output);
            using LocalFlowFrame reopened = LocalFrameFileService.Load(output);
            Assert.Null(reopened.ColorCalibration);
            Assert.Equal("基础校正", reopened.CalibrationProvenance!.Template);
            Assert.Equal("dark.dat", Assert.Single(reopened.CalibrationProvenance.Sources).FileName);
            Assert.NotNull(reopened.CalibrationProvenance.Sources[0].FileSha256);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    [Theory]
    [InlineData(false, "png")]
    [InlineData(true, "png")]
    [InlineData(false, "tiff")]
    [InlineData(true, "tiff")]
    public void AcquisitionAndExecutedCalibrationSurviveRawSaveAndLoad(bool memoryOnly, string extension)
    {
        string root = Path.Combine(Path.GetTempPath(), "cv-acquisition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        bool cacheEnabled = CVFileReadCache.IsEnabled;
        try
        {
            if (memoryOnly) CVFileReadCache.IsEnabled = true;
            string calibration = Path.Combine(root, "色度.dat"), path = Path.Combine(root, "capture.cvraw");
            File.WriteAllText(calibration, """{"a":1,"b":0,"c":0,"d":0,"e":2,"f":0,"g":0,"h":0,"i":3}""");
            string expectedHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(calibration)));
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(3, 2, 16, 3);
            var acquisition = new ImageAcquisitionRecord
            {
                OpticalCenter = new(1.25, 0),
                SensorRoi = new(2, 3, 3, 2),
                Camera = new() { DeviceName = "相机一", DeviceCode = "DEV.Camera.1", CameraId = "CAM-123", Model = "HK_USB" },
                CapturedUtc = new DateTime(2026, 10, 23, 0, 1, 2, DateTimeKind.Utc),
                Width = 3, Height = 2, BitsPerChannel = 16, Channels = 3,
                Exposure = [10, 20, 30], ExposureUnit = "ms", Gain = 2, NdPort = 4, AverageCount = 3
            };
            using LocalFlowFrame frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = 3, Height = 2, SourceBpp = 16, Channels = 3, Gain = 2,
                Exposure = [10, 20, 30], Acquisition = acquisition
            }, raw.Data.Length, 0);
            using (var lease = frame.Acquire()) Marshal.Copy(raw.Data, 0, lease.RawPointer, raw.Data.Length);
            using LocalCalibrationCacheManager manager = new("test-acquisition");
            var plan = manager.Prepare([new("color", CalibrationType.LumFourColor, "色度", "色度.dat", calibration)], "模板A");
            plan.Apply(frame, CalibrationOutputMode.DeferredColor);
            var provenance = Assert.IsType<ImageCalibrationSummary>(frame.CalibrationProvenance);
            Assert.Equal(expectedHash, Assert.Single(provenance.Sources).FileSha256);
            // Saving must retain the resource actually loaded, even after the external template changes.
            File.WriteAllText(calibration, "{}");
            LocalFrameFileService.SaveCapture(frame, path, memoryOnly ? CVFileSaveMode.MemoryOnly : CVFileSaveMode.Synchronous);
            CVFileMetadata.SetProperty(path, "future.record", 77, [1, 2]);
            CameraFileTestData.WriteCalibration(path, frame.ColorCalibration!, true);
            using LocalFlowFrame reopened = LocalFrameFileService.Load(path);
            Assert.Equal("CAM-123", reopened.Metadata.Acquisition!.Camera!.CameraId);
            Assert.Equal(acquisition.OpticalCenter, reopened.Metadata.Acquisition.OpticalCenter);
            Assert.Equal(acquisition.SensorRoi, reopened.Metadata.Acquisition.SensorRoi);
            Assert.Equal(acquisition.CapturedUtc, reopened.Metadata.Acquisition.CapturedUtc);
            Assert.Equal(4, reopened.Metadata.Acquisition.NdPort);
            Assert.Equal(new float[] { 10, 20, 30 }, reopened.Metadata.Acquisition.Exposure);
            Assert.Equal(expectedHash, Assert.Single(reopened.CalibrationProvenance!.Sources).FileSha256);
            Assert.Equal("色度.dat", reopened.CalibrationProvenance.Sources[0].FileName);
            Assert.Equal(77u, CVFileMetadata.Read(path)["future.record"].Version);
            using CVCIEFile loaded = CVFileUtil.OpenLocalCVFile(path);
            Assert.Equal(1u, loaded.Version);
            Assert.Equal(raw.Data, loaded.Data);
            var parameters = VExportCIE.CreateTiffParameters(loaded, "Src");
            Assert.Equal(4, parameters.NdPort);
            Assert.Equal("CAM-123", parameters.Acquisition!.Camera!.CameraId);
            VExportCIE export = new(path)
            {
                SavePath = root, Name = "measurement", ExportImageFormat = extension == "png" ? ImageFormat.Png : ImageFormat.Tiff,
                IsExportSrc = true, IsExportChannelX = false, IsExportChannelY = false, IsExportChannelZ = false
            };
            VExportCIE.SaveToTifOrThrow(export);
            WpfTestHost.Invoke(() =>
            {
                using var stream = File.OpenRead(Path.Combine(root, "measurement." + extension));
                var pixels = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                Assert.True(ColorVisionTiffParameters.TryRead(pixels.Metadata as BitmapMetadata, out var exported));
                Assert.Equal("CAM-123", exported!.Acquisition!.Camera!.CameraId);
                Assert.Equal(acquisition.OpticalCenter, exported.Acquisition.OpticalCenter);
                Assert.Equal(acquisition.SensorRoi, exported.Acquisition.SensorRoi);
                var config = new ImageViewConfig();
                Opentif.ApplyColorVisionMetadata(config, exported);
                Assert.Equal(1.25, config.GetProperties<double>("ColorVision.Camera.OpticalCenterX"));
                Assert.Equal(0, config.GetProperties<double>("ColorVision.Camera.OpticalCenterY"));
                Assert.Equal(expectedHash, Assert.Single(exported.CalibrationSummary!.Sources).FileSha256);
                Assert.NotNull(exported.Calibration);
                config.SetImageMetadata(ImageViewPropertyKeys.Cols, 3);
                config.SetImageMetadata(ImageViewPropertyKeys.Rows, 2);
                var info = Assert.IsType<ImageStatusBarInfo>(ImageStatusBarInfo.Create(config, detailed: true));
                var fields = info.Groups.SelectMany(g => g.Fields).ToArray();
                Assert.Contains(fields, f => f.Label == SettingsText.SensorRoi && f.Value == "(2, 3)  ·  3 × 2 px");
                Assert.Contains(fields, f => f.Label == SettingsText.OpticalCenter && f.Value.Contains("1.25", StringComparison.Ordinal));
                Assert.Contains(fields, f => f.Label == SettingsText.CorrectionTemplate && f.Value == "模板A");
                Assert.Contains(fields, f => f.Label == SettingsText.CalibrationTypeName(8) && f.Value == "色度.dat");
                Assert.Contains(fields, f => f.Value == expectedHash);
                Assert.DoesNotContain(fields, f => f.Value.Contains("System.", StringComparison.Ordinal));
                Assert.Equal(ColorVisionPixelBinding.ComputeSha256(pixels), exported.PixelSha256);
            });
            if (memoryOnly) Assert.False(File.Exists(path));
        }
        finally
        {
            CVFileReadCache.Release(); CVFileReadCache.IsEnabled = cacheEnabled;
            foreach (string file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("future")]
    [InlineData("invalid")]
    public void MissingUnknownAndInvalidOptionalRecordsDoNotChangeLegacyPixels(string mode)
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-acquisition-{Guid.NewGuid():N}.cvraw");
        try
        {
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(3, 2, 16, 3);
            Assert.True(CVFileUtil.WriteCVRaw(path, raw));
            if (mode != "legacy") CVFileMetadata.SetProperty(path, CameraFileMetadata.AcquisitionKind,
                mode == "future" ? 99u : 1u, Encoding.UTF8.GetBytes(mode == "future" ? "{}" : "{broken"));
            if (mode != "legacy") CVFileMetadata.SetProperty(path, CameraFileMetadata.ProvenanceKind,
                mode == "future" ? 99u : 1u, Encoding.UTF8.GetBytes("{\"Template\":\"independent\"}"));
            byte[] original = File.ReadAllBytes(path);
            using var frame = LocalFrameFileService.Load(path);
            Assert.Null(frame.Metadata.Acquisition);
            if (mode == "invalid") Assert.Equal("independent", frame.CalibrationProvenance!.Template);
            else Assert.Null(frame.CalibrationProvenance);
            using var lease = frame.Acquire();
            Assert.Equal(raw.Data, lease.CopyRawToArray());
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }
}
