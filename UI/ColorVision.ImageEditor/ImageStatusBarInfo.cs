using ColorVision.ImageEditor.Settings;
using ColorVision.ImageEditor.Tif;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Media;

namespace ColorVision.ImageEditor;

internal sealed record ImageStatusBarField(string Label, string Value);
internal sealed record ImageInformationGroup(string Title, IReadOnlyList<ImageStatusBarField> Fields, bool Collapsed = false);

internal sealed record ImageStatusBarInfo(
    string Summary, string DisplayName, string? FilePath, string PixelSummary, IReadOnlyList<ImageInformationGroup> Groups)
{
    internal static ImageStatusBarInfo? Create(ImageViewConfig config, bool detailed = false)
    {
        int width = config.GetProperties<int>(ImageViewPropertyKeys.Cols);
        int height = config.GetProperties<int>(ImageViewPropertyKeys.Rows);
        if (width <= 0 || height <= 0)
        {
            width = config.GetProperties<int>(ImageViewPropertyKeys.ImageWidth);
            height = config.GetProperties<int>(ImageViewPropertyKeys.ImageHeight);
        }
        if (width <= 0 || height <= 0) return null;

        int channels = config.GetProperties<int>(ImageViewPropertyKeys.Channel);
        int depth = config.GetProperties<int>(ImageViewPropertyKeys.Depth);
        string? filePath = string.IsNullOrWhiteSpace(config.FilePath) ? null : config.FilePath;
        string? fileName = Path.GetFileName(filePath);
        string? extension = Path.GetExtension(filePath)?.ToUpperInvariant();
        string dimensions = $"{width} × {height} px";
        var chunks = new List<string> { dimensions };
        if (channels > 0) chunks.Add($"{SettingsText.Channels} {channels}");
        if (depth > 0) chunks.Add($"{depth} bit");
        if (!string.IsNullOrEmpty(extension)) chunks.Add(extension);
        string pixels = string.Join("  ·  ", chunks);
        string? stem = Path.GetFileNameWithoutExtension(fileName);
        string displayName = string.IsNullOrEmpty(fileName) ? SettingsText.CurrentImage : fileName;

        var groups = new List<ImageInformationGroup>();
        var fields = new List<ImageStatusBarField>();
        // File metadata follows the image across layer changes. Camera selection for measurements
        // is versioned separately and must never be inferred from this read-only display.
        var capture = ReadRecord<ImageAcquisitionRecord>("ColorVision.Acquisition");
        bool hasRecord = config.Properties.ContainsKey(ImageViewPropertyKeys.ColorVisionSchema);
        var camera = capture?.Camera;
        if (capture?.CapturedUtc is { } taken && taken != default)
            Add(SettingsText.CaptureTime, LocalTime(taken));
        else
            Add(SettingsText.CaptureTime, Metadata(ImageViewPropertyKeys.DateTaken) ?? (hasRecord ? SettingsText.MissingRecord : null));

        string? model = camera?.Model ?? Metadata(ImageViewPropertyKeys.CameraModel, "ColorVision.Camera.Model");
        if (detailed)
        {
            Add(SettingsText.CaptureName, camera?.DeviceName ?? Metadata("ColorVision.Camera.Name"));
            Add(DisplayText.Get("相机型号"), model ?? (hasRecord ? SettingsText.MissingRecord : null));
            Add(DisplayText.Get("相机厂商"), camera?.Manufacturer ?? Metadata(ImageViewPropertyKeys.CameraManufacturer, "ColorVision.Camera.Manufacturer"));
            Add(SettingsText.CameraSerial, camera?.SerialNumber);
            Add(SettingsText.DeviceCode, camera?.DeviceCode);
            Add(SettingsText.CameraCode, camera?.CameraCode);
        }
        else
        {
            string cameraName = string.Join("  ·  ", new[] { camera?.DeviceName, model }.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct());
            Add(SettingsText.PhotoCamera, cameraName.Length == 0 && hasRecord ? SettingsText.MissingRecord : cameraName);
        }
        Add(SettingsText.CameraId, camera?.CameraId ?? Metadata("ColorVision.Camera.Id"));
        Add(SettingsText.CaptureMode, camera?.Mode);
        if (capture?.Exposure is { Length: > 0 } exposure)
        {
            string order = string.IsNullOrWhiteSpace(capture.ChannelOrder) ? "" : $" ({capture.ChannelOrder})";
            Add(DisplayText.Get("曝光") + order, $"{string.Join(" / ", exposure)} {capture.ExposureUnit}".TrimEnd());
        }
        else Add(DisplayText.Get("曝光"), Metadata(ImageViewPropertyKeys.ColorVisionExposure, "exp", "Exp"));
        Add(DisplayText.Get("采集增益"), capture?.Gain.ToString() ?? Metadata(ImageViewPropertyKeys.ColorVisionGain, "Gain"));
        if (capture?.NdPort is int nd) Add(SettingsText.NdPort, nd.ToString());
        if (capture?.AverageCount is int count) Add(SettingsText.Averages, count.ToString());
        if (capture?.OpticalCenter is { } center && double.IsFinite(center.X) && double.IsFinite(center.Y))
        {
            string point = detailed ? $"({center.X:R}, {center.Y:R})" : $"({center.X:0.###}, {center.Y:0.###})";
            Add(SettingsText.OpticalCenter, $"{point} px  ·  {SettingsText.Unflipped}");
        }
        if (detailed && capture?.SensorRoi is { } roi)
            Add(SettingsText.SensorRoi, roi is { X: 0, Y: 0, Width: 0, Height: 0 }
                ? SettingsText.FullFrame : $"({roi.X}, {roi.Y})  ·  {roi.Width} × {roi.Height} px");
        Finish(SettingsText.Acquisition);

        if (ReadRecord<ImageCalibrationSummary>("ColorVision.CalibrationSummary") is { } calibration)
        {
            string? kind = calibration.CalibrationType is int type ? SettingsText.CalibrationTypeName(type) : null;
            string? transform = calibration.TransformKind switch
            {
                0 => "RGB → XYZ  (3 × 3)",
                1 => "RGB → XYZ  (a, b, c, d)",
                2 => "RAW → Y",
                _ => null
            };
            Add(SettingsText.CorrectionKind, string.Join("  ·  ", new[] { kind, transform }.Where(s => s != null)));
            Add(SettingsText.CorrectionTemplate, calibration.Template);
            if (detailed)
            {
                if (calibration.CalibratedUtc != default) Add(SettingsText.CorrectionTime, LocalTime(calibration.CalibratedUtc));
                Add(SettingsText.CorrectionBackend, calibration.Backend);
                Add(SettingsText.ReferenceCorrection, calibration.ReferenceCorrection);
            }
            Finish(SettingsText.Correction);
            if (detailed && calibration.Sources is { Length: > 0 } sources)
            {
                foreach (var source in sources)
                {
                    if (source == null) continue;
                    Add(SettingsText.CalibrationTypeName(source.CalibrationType),
                        string.IsNullOrWhiteSpace(source.FileName) ? source.Name : source.FileName);
                }
                Finish(SettingsText.CorrectionSources, collapsed: true);
                foreach (var source in sources)
                    if (source != null) Add(source.FileName ?? source.Name ?? SettingsText.CalibrationTypeName(source.CalibrationType), source.FileSha256);
                Finish($"{SettingsText.FileFingerprints} (SHA-256)", collapsed: true);
            }
        }

        if (detailed)
        {
            Add(SettingsText.ImageName, displayName);
            Add(SettingsText.Dimensions, dimensions);
            if (channels > 0) Add(SettingsText.Channels, channels.ToString());
            if (depth > 0) Add(SettingsText.Depth, $"{depth} bit");
            Add(DisplayText.Get("文件类型"), extension);
            Add(DisplayText.Get("源文件通道数"), Metadata(ImageViewPropertyKeys.ColorVisionSourceChannels, "CVRawSourceChannel"));
            Add(DisplayText.Get("源文件位深"), Metadata(ImageViewPropertyKeys.ColorVisionBpp, "CVRawSourceBpp"));
            Add(DisplayText.Get("关联源文件"), Metadata(ImageViewPropertyKeys.ColorVisionAssociatedSourceFileName, "srcFileName"));
        }
        if (config.Properties.TryGetValue(ImageViewPropertyKeys.PixelFormat, out object? pixel) && pixel is PixelFormat format)
            Add(SettingsText.Format, format.ToString());
        double dpiX = config.GetProperties<double>(ImageViewPropertyKeys.DpiX);
        double dpiY = config.GetProperties<double>(ImageViewPropertyKeys.DpiY);
        if (dpiX > 0 && dpiY > 0) Add("DPI", $"{dpiX:0.##} × {dpiY:0.##}");
        if (filePath != null)
        {
            if (config.Properties.TryGetValue(ImageViewPropertyKeys.FileSize, out object? size) && size is long bytes && bytes >= 0)
                Add(SettingsText.FileSize, $"{bytes:N0} B");
            if (detailed)
            {
                Add(DisplayText.Get("文件创建时间"), Metadata(ImageViewPropertyKeys.FileCreationTime));
                Add(DisplayText.Get("文件修改时间"), Metadata(ImageViewPropertyKeys.FileModifiedTime));
            }
            if (detailed || capture == null) Add(SettingsText.FilePath, filePath);
        }
        Finish(SettingsText.PixelInfo);
        return new(string.IsNullOrEmpty(stem) ? pixels : $"{pixels}  ·  {stem}", displayName, filePath, pixels, groups);

        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(label, value));
        }

        T? ReadRecord<T>(string key) where T : class
        {
            if (config.GetProperties<string>(key) is not { Length: > 0 } json) return null;
            try { return JsonConvert.DeserializeObject<T>(json); }
            catch (JsonException) { return null; }
        }

        void Finish(string title, bool collapsed = false)
        {
            if (fields.Count == 0) return;
            groups.Add(new(title, fields, collapsed));
            fields = [];
        }

        string? Metadata(params string[] keys)
        {
            foreach (string key in keys)
            {
                if (!config.Properties.TryGetValue(key, out object? value) || value == null
                    || value is string text && string.IsNullOrWhiteSpace(text) || value is Array { Length: 0 }) continue;
                return value is DateTime dateTime ? dateTime.ToString("G") : ImageViewConfig.FormatPropertyValue(value);
            }
            return null;
        }
    }

    private static string LocalTime(DateTime utc)
    {
        if (utc.Kind == DateTimeKind.Unspecified) utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
    }
}
