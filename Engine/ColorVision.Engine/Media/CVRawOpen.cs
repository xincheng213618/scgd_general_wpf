using LocalizedText = global::ColorVision.Engine.EngineLocalization;
#pragma warning disable CA1863,CS8604
#pragma warning disable CA1001
using ColorVision.Common.MVVM;
using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.Services.Devices.Algorithm.Views;
using ColorVision.Engine.Services.POI;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Presentation;
using ColorVision.ImageEditor.Tif;
using ColorVision.UI;
using ColorVision.UI.Menus;
using log4net;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.Engine.Media
{
    public record class CalibratedImageCapability(EditorContext EditorContext) : IAsyncImageOpen, IImageOpenContentLifetime, IIEditorToolContextMenu, IImageContentCapability, IImageLuminanceSource
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(CVRawOpen));
        public long? GetCachedFileLength(string filePath) => CVFileReadCache.GetCachedLength(filePath);
        private LocalCameraPreview? _capturedRaw;
        private readonly object _bufferSync = new();
        private CvRawPixelBuffer _rawPixels = new();
        private readonly SemaphoreSlim _fileOpenGate = new(1, 1);
        private long _latestOpenRequest;
        private CvcieMouseMagnifierManager? _cvcieMouseMagnifierManager;
        private CvcieDiagramEditorTool? _cvcieDiagramEditorTool;
        private CvcieMouseProbeOptions? _probeOptions;
        private PoiMeasurementBuffer? _measurementBuffer;
        private EmbeddedProfileLifetime? _embeddedProfileLifetime;
        private long _activationVersion = -1;
        private Task _retiredReaders = Task.CompletedTask;
        private ImageView? _bufferOwner;
        private EventHandler? _bufferCleanup;
        private CvcieFileMeasurements? _fileMeasurements;
        private CvcieFileMeasurements? _failedFileProbe;
        private Task<PoiMeasurementBuffer>? _fileMeasurementTask;
        private CancellationTokenSource? _fileMeasurementCancellation;
        private CancellationTokenSource? _viewPoiRequest;
        public List<List<Point>> Points { get; set; } = new List<List<Point>>();

        public (int pointIndex, int listIndex) FindNearbyPoints(int mousex, int mousey)
        {
            for (int listIndex = 0; listIndex < Points.Count; listIndex++)
            {
                List<Point> pointList = Points[listIndex];
                for (int pointIndex = 0; pointIndex < pointList.Count; pointIndex++)
                {
                    Point point = pointList[pointIndex];
                    double deltaX = point.X - (double)mousex;
                    double deltaY = point.Y - (double)mousey;
                    if (!(Math.Abs(deltaX) > 5.0) && !(Math.Abs(deltaY) > 5.0))
                    {
                        double distance = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
                        if (distance < 5.0)
                        {
                            return (pointIndex: pointIndex, listIndex: listIndex);
                        }
                    }
                }
            }
            return (pointIndex: -1, listIndex: -1);
        }
        bool ShowDateFilePath;

        private string? GetCurrentFilePath()
        {
            return EditorContext.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath)
                ?? EditorContext.Config.GetProperties<string>("FilePath")
                ?? EditorContext.ImageView.Config.FilePath;
        }

        private bool CanCalculateCieForCurrentRaw()
        {
            string? filePath = GetCurrentFilePath();
            if (string.IsNullOrWhiteSpace(filePath) || !(CVFileReadCache.GetCachedLength(filePath).HasValue || File.Exists(filePath)))
            {
                return false;
            }

            if (!string.Equals(Path.GetExtension(filePath), ".cvraw", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return EditorContext.Config.GetProperties<int>("CVRawSourceChannel") == 3;
        }

        private string GetManualCieTitle() => EditorContext.Config.GetProperties<ColorCalibrationSnapshot>(RawCalibrationInformationProvider.MetadataKey) != null
            ? ColorVision.Engine.Properties.Resources.Engine_Msg_CorrectCieCalibration
            : ColorVision.Engine.Properties.Resources.Engine_Msg_CalculateCie;

        private static double ResolveDialogExposure(float[]? exposureValues, int index)
        {
            if (exposureValues != null)
            {
                if (index < exposureValues.Length && exposureValues[index] > 0)
                {
                    return exposureValues[index];
                }

                if (exposureValues.Length == 1 && exposureValues[0] > 0)
                {
                    return exposureValues[0];
                }
            }

            return 0d;
        }


        private static CVRawManualCieConfig CreateManualCieConfig(string filePath, CVCIEFile rawFile)
        {
            CVRawManualCieConfig config = CVRawManualCieConfig.CreateFactoryDefaults();
            CVRawManualCieConfig.Instance.CopyTo(config);

            ApplySourceExposureDefaults(config, rawFile);
            ApplySourceGainDefaults(config, filePath, rawFile);

            return config;
        }

        private static void ApplySourceExposureDefaults(CVRawManualCieConfig config, CVCIEFile rawFile)
        {
            if (config.Texp_x <= 0)
            {
                config.Texp_x = ResolveDialogExposure(rawFile.Exp, 0);
            }

            if (config.Texp_y <= 0)
            {
                config.Texp_y = ResolveDialogExposure(rawFile.Exp, 1);
            }

            if (config.Texp_z <= 0)
            {
                config.Texp_z = ResolveDialogExposure(rawFile.Exp, 2);
            }
        }

        private static void ApplySourceGainDefaults(CVRawManualCieConfig config, string filePath, CVCIEFile rawFile)
        {
            double fallbackGain = IsTifFile(filePath) ? 0d : (rawFile.Gain > 0 ? rawFile.Gain : 0d);
            config.Gain_x = fallbackGain;
            config.Gain_y = fallbackGain;
            config.Gain_z = fallbackGain;
        }

        private static bool IsTifFile(string filePath)
        {
            string extension = Path.GetExtension(filePath);
            return string.Equals(extension, ".tif", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".tiff", StringComparison.OrdinalIgnoreCase);
        }

        private void ShowManualCieDialog()
        {
            string? filePath = GetCurrentFilePath();
            if (string.IsNullOrWhiteSpace(filePath) || !(CVFileReadCache.GetCachedLength(filePath).HasValue || File.Exists(filePath)))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), ColorVision.Engine.Properties.Resources.Engine_Msg_NoCalculableCvRaw, "ColorVision");
                return;
            }

            if (CVFileUtil.ReadCIEFileHeader(filePath, out CVCIEFile rawHeader) <= 0
                || rawHeader.FileExtType != CVType.Raw
                || rawHeader.Channels != 3)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), ColorVision.Engine.Properties.Resources.Engine_Msg_OnlyThreeChannelCvRaw, "ColorVision");
                return;
            }

            rawHeader.FilePath = filePath;

            CVRawManualCieConfig config = CreateManualCieConfig(filePath, rawHeader);
            CVRawManualCieWindow propertyEditorWindow = new CVRawManualCieWindow(config)
            {
                Title = GetManualCieTitle(),
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };

            propertyEditorWindow.Submited += async (_, _) =>
            {
                await CalculateCurrentRawCieAsync(filePath, config);
            };
            propertyEditorWindow.ShowDialog();
        }

        private async Task CalculateCurrentRawCieAsync(string filePath, CVRawManualCieConfig config)
        {
            long contentVersion = EditorContext.ImageView.ContentVersion;
            try
            {
                var calculated = await Task.Run(() =>
                {
                    CVCIEFile rawFile = CVFileUtil.OpenLocalCVFile(filePath);
                    try
                    {
                        var result = CVRawManualCieCalculator.CalculateAndSave(filePath, rawFile, config);
                        return (Result: result, Raw: rawFile, Metadata: ReadCvFileViewMetadata(filePath, null));
                    }
                    catch { rawFile.Dispose(); throw; }
                });
                using CVCIEFile calculatedRaw = calculated.Raw;
                CVRawManualCieCalculator.CalculationResult result = calculated.Result;

                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (EditorContext.ImageView.ContentVersion != contentVersion || !string.Equals(GetCurrentFilePath(), filePath, StringComparison.OrdinalIgnoreCase)) return;
                    try
                    {
                        config.CopyTo(CVRawManualCieConfig.Instance);
                        ConfigService.Instance.SaveConfigs();
                    }
                    catch (Exception saveError)
                    {
                        log.Warn("保存已验证的手动 CIE 校正参数失败。", saveError);
                    }
                    EditorContext.Config.SetImageMetadata("srcFileName", Path.GetFileName(filePath), nameof(CVRawOpen), "手动 CIE 计算的源 CVRAW 文件名");
                    string layerId = (EditorContext.ImageView.ComboBoxLayers.SelectedItem as ColorVision.ImageEditor.Layers.ImageLayerDescriptor)?.Id ?? "composite";
                    CvRawLayerController? controller = InitializeCvFileView(EditorContext.ImageView, filePath, layerId, true,
                        calculated.Metadata, calculatedRaw);
                    _measurementBuffer?.RawSource?.UseCalculatedXyz(result.XyzData);
                    EditorContext.ImageView.EditorContext.IEditorToolFactory.ApplyImageOpenTools(this);
                    if (controller?.DefaultLayer != null) controller.SelectLayer(controller.DefaultLayer);
                    log.Info($"Manual CIE calculated for {filePath}");
                });
            }
            catch (Exception ex)
            {
                log.Error("Manual CIE calculation failed.", ex);
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, "ColorVision");
                    try
                    {
                        if (EditorContext.ImageView.ContentVersion != contentVersion || !string.Equals(GetCurrentFilePath(), filePath, StringComparison.OrdinalIgnoreCase)) return;
                        using CVCIEFile raw = CVFileUtil.OpenLocalCVFile(filePath, CVType.Raw);
                        using OpenCvSharp.Mat mat = raw.ToMat(showErrors: false);
                        if (mat != null && !mat.Empty())
                        {
                            ReplaceMeasurementBuffer(null);
                            EditorContext.Config.SetOpenerRuntime("IsCVCIE", false, nameof(CVRawOpen), "校正失败，继续显示原始 CVRAW");
                            EditorContext.ImageView.OpenImage(mat.CreateDisplayBitmap());
                            InitializeCvFileView(EditorContext.ImageView, filePath, "composite", raw.Channels >= 3,
                                ReadCvFileViewMetadata(filePath, null));
                            EditorContext.ImageView.AttachImageContentCapability(this);
                        }
                    }
                    catch (Exception fallbackError)
                    {
                        log.Warn($"校正失败后的 CVRAW 回退不可用，保留当前图像：{filePath}", fallbackError);
                    }
                });
            }
        }

        internal (int Channels, PoiMeasurementResult[] Results) CalculatePoi(IReadOnlyList<PoiMeasurementPoint> points, bool preserveNonPositiveValues)
        {
            PoiMeasurementBuffer buffer = GetMeasurementBuffer();
            return (buffer.Channels, preserveNonPositiveValues
                ? PoiMeasurementService.CalculateRaw(buffer, points)
                : PoiMeasurementService.Calculate(buffer, points));
        }

        private PoiMeasurementBuffer GetMeasurementBuffer()
        {
            lock (_bufferSync)
            {
                return _measurementBuffer
                    ?? throw new InvalidOperationException("当前 CVCIE 视图没有可用的测量缓冲区。");
            }
        }

        public ValueTask<AlgorithmImageBuffer?> AcquireLuminanceAsync(double dpiX, double dpiY, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_bufferSync)
            {
                if (_fileMeasurements is { } file)
                    return new(Task.Run<AlgorithmImageBuffer?>(() => file.ReadLuminance(dpiX, dpiY, cancellationToken), cancellationToken));
                if (_measurementBuffer is not { } buffer) return new((AlgorithmImageBuffer?)null);
                return new(Task.Run<AlgorithmImageBuffer?>(() =>
                {
                    int channel = buffer.Channels == 3 ? 1 : 0;
                    int stride = checked(buffer.Width * sizeof(float));
                    byte[] data = buffer.RawSource is { } raw ? raw.CreateChannel(channel, cancellationToken)
                        : buffer.Borrow((ptr, _) =>
                        {
                            int length = checked(stride * buffer.Height);
                            var values = GC.AllocateUninitializedArray<byte>(length);
                            Marshal.Copy(IntPtr.Add(ptr, checked(channel * length)), values, 0, length);
                            return values;
                        });
                    cancellationToken.ThrowIfCancellationRequested();
                    return new AlgorithmImageBuffer(buffer.Width, buffer.Height, stride, AlgorithmImageFormat.Gray32Float, data, dpiX, dpiY);
                }, cancellationToken));
            }
        }

        public ValueTask<AlgorithmResult> CheckRingGhostSaturationAsync(AlgorithmResult result, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_bufferSync)
            {
                if (_measurementBuffer?.RawSource is not { } raw) return new(result);
                return new(Task.Run(() => LocalRingGhostRawSaturation.Apply(result, raw, cancellationToken), cancellationToken));
            }
        }

        internal ValueTask<PoiMeasurementBuffer> PrepareMeasurementAsync()
        {
            lock (_bufferSync)
            {
                if (_measurementBuffer != null) return new(_measurementBuffer);
                var file = _fileMeasurements ?? throw new InvalidOperationException("当前图像没有可用的 CIE 测量数据。");
                if (_fileMeasurementTask == null)
                {
                    var cancellation = new CancellationTokenSource();
                    CancellationToken token = cancellation.Token;
                    _fileMeasurementCancellation = cancellation;
                    _fileMeasurementTask = Task.Run(() =>
                    {
                        try
                        {
                            PoiMeasurementBuffer buffer = file.Load(token);
                            lock (_bufferSync)
                            {
                                if (ReferenceEquals(_fileMeasurementCancellation, cancellation))
                                {
                                    _measurementBuffer = buffer;
                                    return buffer;
                                }
                            }
                            buffer.Dispose();
                            throw new OperationCanceledException(token);
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            token.ThrowIfCancellationRequested();
                            log.Warn("CVCIE 测量数据加载失败。", error);
                            throw;
                        }
                    }, token);
                }
                return new(_fileMeasurementTask);
            }
        }

        internal ValueTask<CvcieProbeResult?> CalculateProbeAsync(PoiMeasurementPoint point, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            CvcieFileMeasurements? file;
            PoiMeasurementBuffer? buffer;
            lock (_bufferSync)
            {
                buffer = _measurementBuffer;
                file = _fileMeasurements;
                if (ReferenceEquals(file, _failedFileProbe)) file = null;
            }
            if (buffer != null)
            {
                // A TIFF-backed probe can wait for another reader to finish materializing RAW or XYZ.
                if (buffer.RawSource?.UsesBackgroundProbe == true) return new(CalculateDeferredProbeAsync(buffer, point, token));
                return new(CalculateBufferedProbe(buffer, point));
            }
            return file == null ? new((CvcieProbeResult?)null) : new(CalculateFileProbeAsync(file, point, token));
        }

        private async Task<CvcieProbeResult?> CalculateDeferredProbeAsync(PoiMeasurementBuffer buffer, PoiMeasurementPoint point, CancellationToken token)
        {
            try
            {
                CvcieProbeResult result = await Task.Run(() =>
                    new CvcieProbeResult(buffer.Channels, buffer.RawSource!.Calculate([point], false, token)[0]), token);
                token.ThrowIfCancellationRequested();
                lock (_bufferSync) return ReferenceEquals(buffer, _measurementBuffer) ? result : null;
            }
            catch (ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                lock (_bufferSync)
                    if (!ReferenceEquals(buffer, _measurementBuffer)) return null;
                throw;
            }
        }

        private async Task<CvcieProbeResult?> CalculateFileProbeAsync(CvcieFileMeasurements file, PoiMeasurementPoint point, CancellationToken token)
        {
            try
            {
                CvcieProbeResult? result = await Task.Run(() => file.CalculateProbe(point, token), token);
                token.ThrowIfCancellationRequested();
                ValueTask<PoiMeasurementBuffer> pending;
                lock (_bufferSync)
                {
                    if (!ReferenceEquals(file, _fileMeasurements)) return null;
                    if (result != null) return result;
                    // Exceptionally large regions use the existing shared full-image measurement snapshot.
                    pending = PrepareMeasurementAsync();
                }
                PoiMeasurementBuffer buffer = await pending;
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(buffer, _measurementBuffer)) return null;
                return CalculateBufferedProbe(buffer, point);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            {
                token.ThrowIfCancellationRequested();
                lock (_bufferSync)
                {
                    if (!ReferenceEquals(file, _fileMeasurements) || ReferenceEquals(file, _failedFileProbe)) return null;
                    _failedFileProbe = file;
                }
                log.Warn("CVCIE 探针读取失败。", error);
                return null;
            }
        }

        private static CvcieProbeResult CalculateBufferedProbe(PoiMeasurementBuffer buffer, PoiMeasurementPoint point)
            => new(buffer.Channels, PoiMeasurementService.Calculate(buffer, point));

        private void RetireFileMeasurementLocked()
        {
            _viewPoiRequest?.Cancel();
            _fileMeasurements = null;
            _failedFileProbe = null;
            _fileMeasurementTask = null;
            _fileMeasurementCancellation?.Cancel();
            _fileMeasurementCancellation?.Dispose();
            _fileMeasurementCancellation = null;
        }

        private void ReplaceMeasurementBuffer(PoiMeasurementBuffer? buffer)
        {
            PoiMeasurementBuffer? previous;
            lock (_bufferSync)
            {
                RetireFileMeasurementLocked();
                previous = _measurementBuffer;
                if (!ReferenceEquals(previous, buffer))
                {
                    _embeddedProfileLifetime?.Retire();
                    _embeddedProfileLifetime = null;
                }
                _measurementBuffer = buffer;
            }
            if (!ReferenceEquals(previous, buffer)) previous?.Dispose();
        }

        private void RegisterBufferLifecycle(ImageView imageView)
        {
            if (_bufferOwner != null && _bufferCleanup != null)
            {
                _bufferOwner.Config.Cleared -= _bufferCleanup;
            }

            _bufferOwner = imageView;
            EventHandler? cleanup = null;
            cleanup = (_, _) =>
            {
                if (!ReferenceEquals(_bufferCleanup, cleanup)) return;
                if (_bufferOwner != null && _bufferCleanup != null)
                {
                    _bufferOwner.Config.Cleared -= _bufferCleanup;
                }
                ReplaceMeasurementBuffer(null);
                _probeOptions = null;
                _bufferOwner = null;
                _bufferCleanup = null;
            };
            _bufferCleanup = cleanup;
            imageView.Config.Cleared += _bufferCleanup;
        }

        private sealed record CvFileViewMetadata(CVCIEFile Header, int HeaderEnd, ColorVisionTiffParameters Parameters, ColorCalibrationSnapshot? Calibration,
            CvcieAssociatedSource? AssociatedSource, List<List<Point>>? PointRows, IReadOnlyList<ImageProfileSourceOption>? ProfileSources);

        private static CvFileViewMetadata? ReadCvFileViewMetadata(string filePath, string? pointsPath, Stream? verifiedFile = null)
        {
            int index = verifiedFile == null
                ? CVFileUtil.ReadCIEFileHeader(filePath, out CVCIEFile meta)
                : CVFileUtil.ReadCIEFileHeader(verifiedFile, out meta);
            if (index <= 0)
            {
                meta.Dispose();
                return null;
            }

            bool isCie = string.Equals(Path.GetExtension(filePath), ".cvcie", StringComparison.OrdinalIgnoreCase);
            meta.FileExtType = isCie ? CVType.CIE : CVType.Raw;
            meta.FilePath = filePath;
            IReadOnlyDictionary<string, CVFileProperty>? properties = null;
            if (verifiedFile != null)
            {
                try { properties = CVFileMetadata.ReadFromStream(verifiedFile); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or System.Text.DecoderFallbackException)
                {
                    log.Warn($"图像参数不可用，保留原图：{filePath}", error);
                    properties = new Dictionary<string, CVFileProperty>();
                }
            }
            ColorVisionTiffParameters parameters = VExportCIE.CreateTiffParameters(meta, "Src", properties);
            if (!isCie)
            {
                ColorCalibrationSnapshot? calibration = null;
                try { calibration = properties == null ? ColorCalibrationSnapshot.Read(filePath, meta) : ColorCalibrationSnapshot.Read(properties, meta); }
                catch (Exception ex) { log.Warn($"RAW 色度参数不可用，保留原图：{filePath}", ex); }
                return new(meta, index, parameters, calibration, null, null, null);
            }

            List<List<Point>>? pointRows = null;
            if (File.Exists(pointsPath))
            {
                log.Info("ShowDateFilePath:" + pointsPath);
                pointRows = ReadOverlayPointRows(pointsPath);
            }

            return new(meta, index, parameters, null, null, pointRows, null);
        }

        internal static List<List<Point>> ReadOverlayPointRows(string path)
        {
            using var reader = new StreamReader(path);
            string[] dimensions = (reader.ReadLine() ?? throw new IndexOutOfRangeException()).Split(',');
            _ = int.Parse(dimensions[0]);
            _ = int.Parse(dimensions[1]);
            _ = reader.ReadLine(); // The legacy format has a second, descriptive header.

            var rows = new List<List<Point>>();
            while (reader.ReadLine() is string line)
            {
                var points = new List<Point>();
                ReadOnlySpan<char> row = line.AsSpan();
                var coordinates = row.Split(',');
                while (coordinates.MoveNext())
                {
                    bool hasX = double.TryParse(row[coordinates.Current], out double x);
                    if (!coordinates.MoveNext())
                    {
                        if (hasX) throw new IndexOutOfRangeException();
                        break;
                    }
                    if (hasX && double.TryParse(row[coordinates.Current], out double y))
                        points.Add(new Point(x, y));

                    // The other two fields in each group are not used for the overlay.
                    if (!coordinates.MoveNext() || !coordinates.MoveNext()) break;
                }
                rows.Add(points);
            }
            return rows;
        }

        private CvRawLayerController? InitializeCvFileView(ImageView imageView, string filePath, string displayedLayerId, bool hasRgbLayers,
            CvFileViewMetadata? metadata, CVCIEFile? loadedRaw = null, CvcieFileRevision? fileRevision = null)
        {
            imageView.Config.SetImageMetadata(RawCalibrationInformationProvider.MetadataKey, null, nameof(CVRawOpen), "CVRAW 尾部保存的实际色度校正参数（只读）");
            if (metadata == null) return null;

            imageView.Config.FilePath = filePath;
            CVCIEFile meta = metadata.Header;
            int index = metadata.HeaderEnd;
            imageView.EditorContext.ProcessingContext.ProfileMeasurementSources = metadata.ProfileSources;
            ColorVisionTiffParameters parameterRecord = metadata.Parameters;
            imageView.SetImageParameterRecord(parameterRecord);

            if (meta.FileExtType != CVType.CIE)
            {
                ReplaceMeasurementBuffer(null);
                imageView.Config.SetOpenerRuntime("IsCVCIE", false, nameof(CVRawOpen), "文件仍为 RAW");
                imageView.Config.SetOpenerRuntime("HasCieMeasurements", false, nameof(CVRawOpen), "是否具有 CIE 测量数据源");
                ColorCalibrationSnapshot? snapshot = metadata.Calibration;
                imageView.Config.SetImageMetadata(RawCalibrationInformationProvider.MetadataKey, snapshot, nameof(CVRawOpen), "CVRAW 尾部保存的实际色度校正参数（只读）");
                if (snapshot != null)
                {
                    parameterRecord.CalibrationSummary = snapshot.ToSummary();
                    imageView.SetImageParameterRecord(parameterRecord);
                }
                if (snapshot?.CanReplay == true)
                {
                    CVCIEFile raw = loadedRaw ?? CVFileUtil.OpenLocalCVFile(filePath);
                    PoiMeasurementBuffer buffer;
                    try { buffer = new PoiMeasurementBuffer(raw, snapshot); }
                    finally { if (loadedRaw == null) raw.Dispose(); }
                    ReplaceMeasurementBuffer(buffer);
                    InstallProfileSources(buffer, snapshot);
                    _probeOptions = CvcieMouseProbeOptions.GetOrCreate(imageView);
                    ShowDateFilePath = false;
                    Points.Clear();
                    RegisterBufferLifecycle(imageView);
                    imageView.Config.SetOpenerRuntime("HasCieMeasurements", true, nameof(CVRawOpen), "RAW 与当前色度参数可按需测量");
                    imageView.Config.SetOpenerRuntime("meta", meta, nameof(CVRawOpen), "RAW 原始文件头");
                    imageView.Config.SetOpenerRuntime("Exp", snapshot.Exposure, nameof(CVRawOpen), "色度校正实际曝光");
                    CvRawLayerController calibrated = CvRawLayerController.CreateCalibratedRaw(imageView, filePath, buffer.RawSource!, displayedLayerId,
                        sourcePixels: null, includeSrgb: true);
                    imageView.SetLayerController(calibrated);
                    imageView.EditorContext.IEditorToolFactory.ApplyImageOpenTools(this);
                    return calibrated;
                }
                CvRawLayerController rawController = CvRawLayerController.Create(imageView, filePath, isCie: false, meta.Channels, meta.Bpp, hasRgbLayers: meta.Channels >= 3, displayedLayerId);
                imageView.SetLayerController(rawController);
                return rawController;
            }
            CvcieFileRevision revision = fileRevision ?? throw new InvalidOperationException("缺少 CVCIE 文件版本。");

            ReplaceMeasurementBuffer(null);
            lock (_bufferSync)
            {
                _fileMeasurements = new CvcieFileMeasurements(filePath, revision, index, meta.Version, meta.Cols,
                    meta.Rows, meta.Bpp, meta.Channels);
            }

            ShowDateFilePath = false;
            if (metadata.PointRows != null)
            {
                Points.Clear();
                Points.AddRange(metadata.PointRows);
                ShowDateFilePath = true;
            }

            RegisterBufferLifecycle(imageView);

            CvcieMouseProbeOptions probeOptions = CvcieMouseProbeOptions.GetOrCreate(imageView);
            _probeOptions = probeOptions;
            log.Debug(JsonConvert.SerializeObject(meta));
            imageView.Config.SetOpenerRuntime("IsCVCIE", true, nameof(CVRawOpen), "当前视图是否由 CVCIE 打开器接管");
            imageView.Config.SetOpenerRuntime("HasCieMeasurements", true, nameof(CVRawOpen), "CVCIE 内嵌测量数据");

            if (ReferenceEquals(imageView.EditorContext.IImageOpen, this)
                && string.Equals(imageView.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), filePath, StringComparison.Ordinal))
            {
                imageView.EditorContext.IEditorToolFactory.ApplyImageOpenTools(this);
            }

            imageView.Config.SetOpenerRuntime("meta", meta, nameof(CVRawOpen), "CVCIE 文件头和原始缓冲元信息");
            imageView.Config.SetOpenerRuntime("index", index, nameof(CVRawOpen), "CVCIE 数据块索引");
            imageView.Config.SetOpenerRuntime("Exp", meta.Exp, nameof(CVRawOpen), "当前 CVCIE 曝光数组");

            if (metadata.AssociatedSource is { } associated)
            {
                meta.SrcFileName = associated.Path;
            }

            imageView.Config.SetOpenerRuntime("meta", meta, nameof(CVRawOpen), "CVCIE 文件头和原始缓冲元信息");
            CvRawLayerController controller = CvRawLayerController.Create(imageView, filePath, isCie: true, meta.Channels, meta.Bpp,
                hasRgbLayers, displayedLayerId, revision, metadata.AssociatedSource);
            imageView.SetLayerController(controller);
            return controller;
        }

        public void AttachLiveCvcie(ImageView imageView, uint width, uint height, uint bpp, uint channels, byte[] xyzData, float[] exposure)
        {
            if (imageView.ViewBitmapSource is not WriteableBitmap source) return;
            string? userSelectedLayerId = imageView.UserSelectedLayerId;

            imageView.ReleaseImageContent();
            PoiMeasurementBuffer measurementBuffer = new(
                xyzData,
                checked((int)width),
                checked((int)height),
                checked((int)bpp),
                checked((int)channels));
            ReplaceMeasurementBuffer(measurementBuffer);

            ShowDateFilePath = false;
            Points.Clear();
            RegisterBufferLifecycle(imageView);
            _probeOptions = CvcieMouseProbeOptions.GetOrCreate(imageView);

            imageView.Config.SetImageMetadata("FileExtType", CVType.CIE, nameof(CVRawOpen), "当前视图以本地内存 CVCIE 结果接入");
            imageView.Config.SetOpenerRuntime("IsCVCIE", true, nameof(CVRawOpen), "当前视图是否由 CVCIE 打开器接管");
            imageView.Config.SetOpenerRuntime("HasCieMeasurements", true, nameof(CVRawOpen), "当前内存 CVCIE 提供色度测量数据");
            imageView.Config.SetOpenerRuntime("Exp", exposure, nameof(CVRawOpen), "当前内存 CVCIE 曝光数组");

            imageView.EditorContext.IImageOpen = this;
            imageView.AttachImageContentCapability(this);

            CVCIEFile xyz = new()
            {
                Cols = checked((int)width), Rows = checked((int)height), Bpp = checked((int)bpp),
                Channels = checked((int)channels), FileExtType = CVType.CIE, Data = xyzData,
            };
            CvRawLayerController controller = CvRawLayerController.CreateLive(imageView, xyz, source, "composite");
            imageView.SetLayerController(controller);

            string requestedLayerId = userSelectedLayerId ?? (CvcieDisplayConfig.Current.EnableTrueColor ? "cie-srgb" : "composite");
            if (requestedLayerId != "composite"
                && controller.Layers.FirstOrDefault(layer => layer.Id == requestedLayerId) is { Kind: ColorVision.ImageEditor.Layers.ImageLayerKind.Derived } selected)
            {
                _ = controller.SelectLayerAsync(selected, syncControllerSelection: true);
            }
        }

        internal bool TryAttachCapturedRaw(ImageView imageView, LocalCameraPreview capture, string? userSelectedLayerId)
        {
            var display = imageView.ViewBitmapSource as WriteableBitmap;
            WriteableBitmap frozenComposite = capture.Bitmap;
            if (!frozenComposite.IsFrozen || display == null || frozenComposite.Format != display.Format
                || frozenComposite.PixelWidth != display.PixelWidth || frozenComposite.PixelHeight != display.PixelHeight)
                throw new ArgumentException("The frozen composite must match the published capture bitmap.", nameof(capture));

            long revision = imageView.ImageRevision;
            long contentVersion = imageView.ContentVersion;
            Task fileOpen = imageView.ImageOpenCompletion;

            bool OwnsDisplay(long version) => imageView.IsCurrentImageRevision(revision)
                && imageView.ContentVersion == version
                && ReferenceEquals(imageView.ViewBitmapSource, display)
                && ReferenceEquals(imageView.ImageOpenCompletion, fileOpen);

            imageView.ReleaseImageContent();
            if (!OwnsDisplay(contentVersion + 1)) return false;

            var metadata = capture.Metadata;
            CVCIEFile? xyz = capture.CieData.Length == 0 ? null : new CVCIEFile
            {
                Cols = metadata.Width, Rows = metadata.Height, Bpp = metadata.CieBpp,
                Channels = capture.CieData.Length / checked(metadata.Width * metadata.Height * (metadata.CieBpp / 8)),
                FileExtType = CVType.CIE, Data = capture.CieData,
            };
            PoiMeasurementBuffer? measurementBuffer = xyz != null
                ? new PoiMeasurementBuffer(xyz.Data, xyz.Cols, xyz.Rows, xyz.Bpp, xyz.Channels)
                : capture.CreateReplayMeasurement();
            ReplaceMeasurementBuffer(measurementBuffer);

            ShowDateFilePath = false;
            Points.Clear();
            if (measurementBuffer != null)
            {
                RegisterBufferLifecycle(imageView);
                _probeOptions = CvcieMouseProbeOptions.GetOrCreate(imageView);
                InstallProfileSources(measurementBuffer, capture.RawCalibration);
            }

            BindCapturedRawImage(capture);
            imageView.Config.SetOpenerRuntime("IsCVCIE", false, nameof(CVRawOpen), "相机捕获保持 RAW 身份");
            imageView.Config.SetOpenerRuntime("HasCieMeasurements", measurementBuffer != null, nameof(CVRawOpen), "当前采集是否提供色度测量数据");
            imageView.Config.SetOpenerRuntime("Exp", (float[])capture.Exposure.Clone(), nameof(CVRawOpen), "本次采集曝光数组");
            if (measurementBuffer != null) imageView.AttachImageContentCapability(this);

            long attachedVersion = contentVersion + (measurementBuffer != null ? 2 : 1);
            if (!OwnsDisplay(attachedVersion)) return false;

            string requestedLayerId = userSelectedLayerId ?? (CvcieDisplayConfig.Current.EnableTrueColor ? "cie-srgb" : "composite");
            bool selectRawChannel = metadata.Channels >= 3 && requestedLayerId is "red" or "green" or "blue";
            CvRawLayerController controller = CvRawLayerController.CreateCapturedRaw(imageView, capture, xyz,
                measurementBuffer?.RawSource, selectRawChannel ? requestedLayerId : "composite");
            imageView.SetLayerController(controller);
            if (!OwnsDisplay(attachedVersion)) return false;

            if (selectRawChannel)
            {
                imageView.ApplySelectedSourceChannel();
            }
            else if (requestedLayerId != "composite"
                && controller.Layers.FirstOrDefault(layer => layer.Id == requestedLayerId) is { Kind: ColorVision.ImageEditor.Layers.ImageLayerKind.Derived } derived)
            {
                _ = controller.SelectLayerAsync(derived, syncControllerSelection: true);
            }

            return imageView.ContentVersion == attachedVersion
                && ReferenceEquals(imageView.EditorContext.IImageOpen, this)
                && ReferenceEquals(imageView.ImageOpenCompletion, fileOpen);
        }


        public IEnumerable<IEditorTool> GetEditorTools()
        {
            if (!EditorContext.Config.GetProperties<bool>("IsCVCIE") && !EditorContext.Config.GetProperties<bool>("HasCieMeasurements"))
            {
                yield break;
            }

            _cvcieMouseMagnifierManager ??= new CvcieMouseMagnifierManager(
                EditorContext,
                CalculateProbeAsync,
                () => ShowDateFilePath,
                FindNearbyPoints,
                () => _probeOptions ?? CvcieMouseProbeOptions.GetOrCreate(EditorContext.ImageView));

            _cvcieDiagramEditorTool ??= new CvcieDiagramEditorTool(
                EditorContext,
                CalculateProbeAsync,
                () => _probeOptions ?? CvcieMouseProbeOptions.GetOrCreate(EditorContext.ImageView));

            yield return _cvcieMouseMagnifierManager;
            yield return _cvcieDiagramEditorTool;
        }

        public void OnEditorToolsActivated(EditorContext context)
        {
        }

        public void OnEditorToolsDeactivated(EditorContext context)
        {
            _cvcieDiagramEditorTool?.Deactivate();
            if (_cvcieMouseMagnifierManager != null)
            {
                _cvcieMouseMagnifierManager.IsChecked = false;
            }
        }
        private sealed class ViewPoiRequest
        {
            public required BaseProperties DrawProperties { get; init; }
            public required PoiPoint Point { get; init; }
            public required Func<bool> MatchesGeometry { get; init; }
            public PoiMeasurementPoint MeasurementPoint { get; init; }
            public ClosedPixelRegion? Region { get; init; }
        }

        private List<ViewPoiRequest> CreateViewPoiRequests()
        {
            List<ViewPoiRequest> requests = new();
            foreach (var drawing in EditorContext.DrawingVisualLists)
            {
                BaseProperties properties = drawing.BaseAttribute;
                if (properties is PolygonProperties { IsClosed: false })
                    throw new ArgumentException($"多边形 {properties.Id} 尚未闭合，请在图形属性或右键菜单中启用“闭合区域”。");
                ClosedPixelRegion? region = properties switch
                {
                    CircleProperties ellipse when ellipse.Radius != ellipse.RadiusY => ClosedPixelRegion.Ellipse(ellipse.Center, ellipse.Radius, ellipse.RadiusY, ellipse.Rotation),
                    RectangleProperties rectangle when rectangle.Rotation != 0 => ClosedPixelRegion.Polygon(new[] { rectangle.Rect.TopLeft, rectangle.Rect.TopRight, rectangle.Rect.BottomRight, rectangle.Rect.BottomLeft }, rectangle.Rotation),
                    PolygonProperties polygon when polygon.IsClosed => ClosedPixelRegion.Polygon(polygon.Points, polygon.Rotation),
                    _ => null
                };
                if (region != null)
                {
                    Rect bounds = RegionGeometry.LocalBounds((RegionProperties)properties);
                    requests.Add(new ViewPoiRequest
                    {
                        DrawProperties = properties,
                        Region = region,
                        MatchesGeometry = CaptureGeometry((RegionProperties)properties),
                        Point = new PoiPoint
                        {
                            Name = properties is ITextProperties text ? text.Text : properties.Id.ToString(),
                            PixelX = bounds.X + bounds.Width / 2, PixelY = bounds.Y + bounds.Height / 2,
                            Width = bounds.Width, Height = bounds.Height,
                            PointType = region.IsEllipse ? PoiShape.Circle : properties is RectangleProperties ? PoiShape.Rect : PoiShape.Polygon,
                            RegionShapeName = region.IsEllipse ? "椭圆" : properties is RectangleProperties ? "矩形" : "多边形"
                        }
                    });
                    continue;
                }
                PoiPoint? point = properties switch
                {
                    CircleTextProperties circle => CreateCirclePoint(
                        circle.Text,
                        (int)circle.Center.X,
                        (int)circle.Center.Y,
                        Math.Max(1, (int)circle.Radius * 2)),
                    CircleProperties circle => CreateCirclePoint(
                        circle.Id.ToString(),
                        (int)circle.Center.X,
                        (int)circle.Center.Y,
                        Math.Max(1, (int)circle.Radius * 2)),
                    RectangleTextProperties rectangle => CreateRectPoint(
                        rectangle.Id.ToString(),
                        (int)(rectangle.Rect.X + rectangle.Rect.Width / 2),
                        (int)(rectangle.Rect.Y + rectangle.Rect.Height / 2),
                        Math.Max(1, (int)rectangle.Rect.Width),
                        Math.Max(1, (int)rectangle.Rect.Height)),
                    RectangleProperties rectangle => CreateRectPoint(
                        rectangle.Id.ToString(),
                        (int)(rectangle.Rect.X + rectangle.Rect.Width / 2),
                        (int)(rectangle.Rect.Y + rectangle.Rect.Height / 2),
                        Math.Max(1, (int)rectangle.Rect.Width),
                        Math.Max(1, (int)rectangle.Rect.Height)),
                    _ => null
                };
                if (point == null) continue;

                PoiMeasurementShape shape = point.PointType switch
                {
                    PoiShape.Point or PoiShape.LegacySolidPoint => PoiMeasurementShape.Point,
                    PoiShape.Circle => PoiMeasurementShape.Circle,
                    PoiShape.Rect or PoiShape.LeftTopRect => PoiMeasurementShape.Rect,
                    _ => throw new NotSupportedException($"Unsupported POI shape: {point.PointType}")
                };
                requests.Add(new ViewPoiRequest
                {
                    DrawProperties = properties,
                    Point = point,
                    MatchesGeometry = CaptureGeometry((RegionProperties)properties),
                    MeasurementPoint = new PoiMeasurementPoint(
                        (int)point.PixelX,
                        (int)point.PixelY,
                        (int)point.Width,
                        (int)point.Height,
                        shape)
                });
            }
            return requests;
        }

        private static Func<bool> CaptureGeometry(RegionProperties properties)
        {
            double rotation = properties.Rotation;
            if (properties is PolygonProperties polygon)
            {
                Point[] vertices = polygon.Points.ToArray();
                return () => polygon.IsClosed && polygon.Rotation == rotation && polygon.Points.SequenceEqual(vertices);
            }
            Rect bounds = RegionGeometry.LocalBounds(properties);
            return () => properties.Rotation == rotation && RegionGeometry.LocalBounds(properties) == bounds;
        }

        private static (int Channels, PoiMeasurementResult[] Results) CalculateViewPoi(
            PoiMeasurementBuffer buffer, IReadOnlyList<CvcieFilePoiRequest> requests, CancellationToken token)
            => CvcieFileMeasurements.CalculateBatch(requests, buffer.Channels, token,
                region => PoiMeasurementService.CalculateRegion(buffer, region, true),
                points => PoiMeasurementService.CalculateRaw(buffer, points));

        private async Task<(int Channels, PoiMeasurementResult[] Results)> CalculateViewPoiAsync(
            List<ViewPoiRequest> regions, CancellationToken token)
        {
            var requests = regions.Select(region => new CvcieFilePoiRequest(region.MeasurementPoint, region.Region, region.Point.Name)).ToArray();
            CvcieFileMeasurements? file;
            lock (_bufferSync)
            {
                file = _measurementBuffer == null && _fileMeasurementTask is not { IsCompleted: false }
                    ? _fileMeasurements : null;
            }

            if (file != null)
            {
                var fromFile = await Task.Run(() => file.TryCalculateSparse(requests, token)
                    ?? file.TryCalculateMapped(requests, token), token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(file, _fileMeasurements)) throw new OperationCanceledException(token);
                if (fromFile is { } measured) return measured;
            }

            PoiMeasurementBuffer buffer = await PrepareMeasurementAsync();
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(buffer, _measurementBuffer)) throw new OperationCanceledException(token);
            using PoiMeasurementBuffer? snapshot = buffer.SharePlanarData();
            return snapshot == null
                ? CalculateViewPoi(buffer, requests, token)
                : await Task.Run(() => CalculateViewPoi(snapshot, requests, token), token);
        }

        private static PoiPoint CreateCirclePoint(string name, int x, int y, int diameter)
            => new()
            {
                Name = name,
                PixelX = x,
                PixelY = y,
                PointType = PoiShape.Circle,
                Width = diameter,
                Height = diameter
            };

        private static PoiPoint CreateRectPoint(string name, int x, int y, int width, int height)
            => new()
            {
                Name = name,
                PixelX = x,
                PixelY = y,
                PointType = PoiShape.Rect,
                Width = width,
                Height = height
            };

        private static void SetLuminanceMessage(BaseProperties properties, double luminance, bool show)
        {
            if (!show) return;
            string message = $"Y:{luminance:F1}";
            properties.IsMeasurementMessage = true;
            properties.Msg = message;
        }

        private static void SetColorMessage(BaseProperties properties, PoiResultCIExyuvData result, bool show)
        {
            if (!show || !CVCIEShowConfig.Instance.IsShowString) return;
            properties.IsMeasurementMessage = true;
            properties.Msg = FormatMessage(CVCIEShowConfig.Instance.Template, result);
        }

        internal async Task ShowViewPoiAsync()
        {
            ImageView view = EditorContext.ImageView;
            view.Dispatcher.VerifyAccess();
            using var request = new CancellationTokenSource();
            lock (_bufferSync)
            {
                if (_viewPoiRequest != null) return;
                _viewPoiRequest = request;
            }

            long contentVersion = view.ContentVersion;
            CancellationToken token = request.Token;
            bool IsCurrent() => !token.IsCancellationRequested && contentVersion == view.ContentVersion;
            try
            {
                CommandManager.InvalidateRequerySuggested();
                Func<double, double> normalize = CVCIEShowConfig.Instance.CreateValueNormalizer();
                List<ViewPoiRequest> regions = CreateViewPoiRequests();
                if (regions.Count == 0) throw new ArgumentException("请先绘制圆、椭圆、矩形或闭合多边形；开放折线需要先闭合。");

                (int channels, PoiMeasurementResult[] measurements) = await CalculateViewPoiAsync(regions, token);
                if (!IsCurrent()) return;

                // Results describe the regions captured at command time. Only unchanged drawings receive labels.
                HashSet<BaseProperties>? annotationTargets = EditorContext.DrawingVisualLists.Count < 1000
                    ? new(EditorContext.DrawingVisualLists.Select(drawing => drawing.BaseAttribute), ReferenceEqualityComparer.Instance)
                    : null;
                bool CanAnnotate(ViewPoiRequest region) => IsCurrent()
                    && annotationTargets?.Contains(region.DrawProperties) == true && region.MatchesGeometry();
                Window? owner = Window.GetWindow(view) ?? Application.Current.GetActiveWindow();
                if (channels == 1)
                {
                    ObservableCollection<PoiResultCIEYData> results = new();
                    for (int index = 0; index < measurements.Length; index++)
                    {
                        ViewPoiRequest region = regions[index];
                        PoiResultCIEYData result = new() { Point = region.Point, Y = normalize(measurements[index].Y) };
                        SetLuminanceMessage(region.DrawProperties, result.Y, CanAnnotate(region));
                        results.Add(result);
                    }
                    if (IsCurrent()) new WindowCVCIE(results) { Owner = owner }.Show();
                }
                else
                {
                    ObservableCollection<PoiResultCIExyuvData> results = new();
                    for (int index = 0; index < measurements.Length; index++)
                    {
                        ViewPoiRequest region = regions[index];
                        PoiMeasurementResult measurement = measurements[index];
                        PoiResultCIExyuvData result = new()
                        {
                            Point = region.Point,
                            X = measurement.X,
                            Y = measurement.Y,
                            Z = measurement.Z,
                            x = measurement.ChromaX,
                            y = measurement.ChromaY,
                            u = measurement.U,
                            v = measurement.V,
                            CCT = measurement.Cct,
                            Wave = measurement.Wave
                        };
                        result.NormalizeXyz(normalize);
                        SetColorMessage(region.DrawProperties, result, CanAnnotate(region));
                        results.Add(result);
                    }
                    if (IsCurrent()) new WindowCVCIE(results) { Owner = owner }.Show();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!IsCurrent()) return;
                log.Error("CVCIE POI calculation failed.", error);
                MessageBox.Show(error.Message, LocalizedText.Get("POI 区域测量"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                lock (_bufferSync) _viewPoiRequest = null;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public List<MenuItemMetadata> GetContextMenuItems()
        {
            List<MenuItemMetadata> menuItems = new List<MenuItemMetadata>();
            if (ReferenceEquals(EditorContext.ImageView.ImageContentCapability, this) && EditorContext.Config.GetProperties<bool>("HasCieMeasurements") && EditorContext.ImageView.ImageContent is { } content)
            {
                menuItems.Add(new MenuItemMetadata
                {
                    Header = "导出测量原图…", GuidId = "CalibratedImageExport", Order = 300,
                    Command = new RelayCommand(_ =>
                    {
                        if (!ReferenceEquals(EditorContext.ImageView.ImageContent, content) || !ReferenceEquals(EditorContext.ImageView.ImageContentCapability, this)) return;
                        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "TIFF|*.tif|PNG|*.png", FileName = System.IO.Path.GetFileNameWithoutExtension(content.FilePath) };
                        if (dialog.ShowDialog() != true) return;
                        if (!ReferenceEquals(EditorContext.ImageView.ImageContent, content) || !ReferenceEquals(EditorContext.ImageView.ImageContentCapability, this)) return;
                        try { CalibratedImageExport.Save(content.Pixels, content.Parameters, dialog.FileName); }
                        catch (Exception error) { MessageBox.Show(error.Message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Warning); }
                    })
                });
            }
            LocalCameraPreview? capturedRaw = GetCapturedRawExportSource();
            WeakReference<LocalCameraPreview>? captureReference = capturedRaw == null ? null : new(capturedRaw);
            string? exportPath = GetExportSourcePath();
            if (captureReference != null || exportPath != null) menuItems.Add(new MenuItemMetadata()
            {
                Header = ColorVision.Engine.Properties.Resources.Export,
                GuidId = "CVCIEExport",
                Order = 301,
                Command = new RelayCommand(_ =>
                {
                    if (captureReference != null)
                    {
                        if (captureReference.TryGetTarget(out var source) && ReferenceEquals(GetCapturedRawExportSource(), source))
                            new ExportCVCIE(new VExportCIE(source)).ShowDialog();
                        return;
                    }
                    if (exportPath == null || !string.Equals(GetExportSourcePath(), exportPath, StringComparison.OrdinalIgnoreCase)) return;
                    try
                    {
                        using (CVFileReadCache.OpenRead(exportPath, populateCache: false)) { }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        MessageBox.Show(string.Format(CultureInfo.CurrentCulture, ColorVision.Engine.Properties.Resources.ExportFailedMessage, error.Message),
                            ColorVision.Engine.Properties.Resources.Export, MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    new ExportCVCIE(exportPath).ShowDialog();
                })
            });

            if (CanCalculateCieForCurrentRaw())
            {
                menuItems.Add(new MenuItemMetadata()
                {
                    Header = GetManualCieTitle(),
                    GuidId = "CVRawCalculateCIE",
                    Order = 302,
                    Command = new RelayCommand(_ => ShowManualCieDialog())
                });
            }
            
            if (EditorContext.Config.GetProperties<bool>("IsCVCIE") || EditorContext.Config.GetProperties<bool>("HasCieMeasurements"))
            {
                MenuItemMetadata menuItemMetadata = new MenuItemMetadata()
                {
                    Header = "POI",
                    GuidId = "POI",
                    Order = 303,
                    Command = new RelayCommand(async _ => await ShowViewPoiAsync(), _ => _viewPoiRequest == null)
                };
                menuItems.Add(menuItemMetadata);
            }
            return menuItems;
        }

        private LocalCameraPreview? GetCapturedRawExportSource()
        {
            if (!ReferenceEquals(EditorContext.IImageOpen, this) || _capturedRaw is not { } capturedRaw) return null;
            return string.Equals(capturedRaw.RawFilePath, EditorContext.Config.FilePath, StringComparison.OrdinalIgnoreCase)
                && ReferenceEquals(capturedRaw.RawCalibration, EditorContext.Config.GetProperties<ColorCalibrationSnapshot>(RawCalibrationInformationProvider.MetadataKey))
                ? capturedRaw : null;
        }

        private void BindCapturedRawImage(LocalCameraPreview capture)
        {
            _capturedRaw = capture;
            ImageViewConfig config = EditorContext.Config;
            if (!string.IsNullOrWhiteSpace(capture.RawFilePath))
            {
                config.SetImageMetadata(ImageViewPropertyKeys.FilePath, capture.RawFilePath, nameof(CVRawOpen), "当前采集帧保存的 CVRAW 路径");
                config.SetImageMetadata(ImageViewPropertyKeys.FileSource, capture.RawFilePath, nameof(CVRawOpen), "当前采集帧保存的 CVRAW 路径");
                config.SetImageMetadata(ImageViewPropertyKeys.FileName, Path.GetFileName(capture.RawFilePath), nameof(CVRawOpen), "当前文件名");
            }
            config.SetImageMetadata("FileExtType", CVType.Raw, nameof(CVRawOpen), "相机 RAW 数据格式");
            config.SetImageMetadata("CVRawSourceChannel", capture.Metadata.Channels, nameof(CVRawOpen), "CVRAW 原始通道数");
            config.SetImageMetadata("CVRawSourceBpp", capture.Metadata.SourceBpp, nameof(CVRawOpen), "CVRAW 原始位深");
            config.SetImageMetadata(RawCalibrationInformationProvider.MetadataKey, capture.RawCalibration, nameof(CVRawOpen), "本次采集的色度校正参数（只读）");
            EditorContext.IImageOpen = this;
        }

        private string? GetExportSourcePath()
        {
            if (!ReferenceEquals(EditorContext.IImageOpen, this)) return null;
            string? path = EditorContext.Config.GetProperties<string>(ImageViewPropertyKeys.FileSource);
            return !string.IsNullOrWhiteSpace(path) && string.Equals(path, GetCurrentFilePath(), StringComparison.OrdinalIgnoreCase)
                && EditorContext.Config.GetProperties<CVType>("FileExtType") is CVType.Raw or CVType.CIE ? path : null;
        }

        public static string FormatMessage(string template, PoiResultCIExyuvData properties)
        {
            template = template.Replace("\\n", Environment.NewLine);
            return Regex.Replace(template, @"@(\w+):([F\d]+)", match =>
            {
                var propertyName = match.Groups[1].Value;
                var format = match.Groups[2].Value;

                var propertyInfo = typeof(PoiResultCIExyuvData).GetProperty(propertyName);
                if (propertyInfo != null)
                {
                    var value = propertyInfo.GetValue(properties);
                    return string.Format($"{{0:{format}}}", value);
                }
                return match.Value;
            });
        }


        public async Task ReleaseContentAsync(bool reuseBuffers)
        {
            _capturedRaw = null;
            Interlocked.Increment(ref _latestOpenRequest);
            ReplaceMeasurementBuffer(null);
            _probeOptions = null;
            if (_bufferOwner != null && _bufferCleanup != null)
                _bufferOwner.Config.Cleared -= _bufferCleanup;
            _bufferOwner = null;
            _bufferCleanup = null;
            // A subsequent RAW read uses the same gate and may reuse its allocation after old readers exit.
            Task readers;
            lock (_bufferSync) readers = _retiredReaders;
            if (reuseBuffers)
            {
                await readers;
                return;
            }
            // Detach now: a later open must never be cleared by this asynchronous retirement.
            CvRawPixelBuffer retired = _rawPixels;
            _rawPixels = new();
            // Never block the UI waiting for a load that may itself be waiting to publish on the UI.
            await _fileOpenGate.WaitAsync();
            try
            {
                await readers;
                retired.Clear();
            }
            finally { _fileOpenGate.Release(); }
        }

        public async void OpenImage(EditorContext context, string? filePath)
        {
            try { await OpenImageAsync(context, filePath); }
            catch (OperationCanceledException) { }
            catch (Exception error) { log.Error("图像打开失败。", error); }
        }

        public async Task OpenImageAsync(EditorContext context, string? filePath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

            _capturedRaw = null;
            context.ImageView.AttachImageContentCapability(null);
            string requestedFilePath = filePath;
            long requestId = Interlocked.Increment(ref _latestOpenRequest);
            bool isRaw = string.Equals(Path.GetExtension(filePath), ".cvraw", StringComparison.OrdinalIgnoreCase);
            bool isCie = string.Equals(Path.GetExtension(filePath), ".cvcie", StringComparison.OrdinalIgnoreCase);
            string? pointsPath = isCie ? ViewAlgorithmConfig.Instance.ShowDateFilePath : null;
            CvRawPixelBuffer rawPixels = _rawPixels;
            // Config.ClearProperties normally does this first. Also protect callers that invoke the opener directly.
            ReplaceMeasurementBuffer(null);
            CvcieDisplayConfig displayConfig = CvcieDisplayConfig.Current;
            CvcieBrightnessMode brightnessMode = displayConfig.BrightnessMode;
            double referenceWhite = displayConfig.ReferenceWhiteLuminance;
            ImageView view = context.ImageView;
            var initialTarget = (Source: view.ViewBitmapSource, Revision: view.ImageRevision, ContentVersion: view.ContentVersion);
            string? userSelectedLayer = initialTarget.Source != null ? view.UserSelectedLayerId : null;
            bool preferSrgb = userSelectedLayer == null ? displayConfig.EnableTrueColor : userSelectedLayer == "cie-srgb";
            var reusableRawLayout = initialTarget.Source is WriteableBitmap { IsFrozen: false } bitmap
                ? (bitmap.PixelWidth, bitmap.PixelHeight, bitmap.Format) : default;

            void VerifyOpenTarget(bool checkCancellation = true)
            {
                if (checkCancellation) cancellationToken.ThrowIfCancellationRequested();
                string? activeFilePath = context.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath);
                if (requestId != Volatile.Read(ref _latestOpenRequest)
                    || !string.Equals(activeFilePath, requestedFilePath, StringComparison.OrdinalIgnoreCase))
                    throw new OperationCanceledException("Image open request was superseded.", cancellationToken);
            }

            void VerifyStagingTarget((ImageSource? Source, long Revision, long ContentVersion)? target, bool checkCancellation = true)
            {
                VerifyOpenTarget(checkCancellation);
                if (target is { } expected && (!view.IsCurrentImageRevision(expected.Revision)
                    || view.ContentVersion != expected.ContentVersion || !ReferenceEquals(view.ViewBitmapSource, expected.Source)))
                    throw new OperationCanceledException("The target image changed during display preparation.", cancellationToken);
            }

            bool gateEntered = false;
            try
            {
                // Finish the previous file load before another request allocates image-sized buffers.
                await _fileOpenGate.WaitAsync(cancellationToken);
                gateEntered = true;
                if (isRaw)
                {
                    Task readers;
                    lock (_bufferSync) readers = _retiredReaders;
                    await readers.WaitAsync(cancellationToken);
                }
                await Task.Run(async () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (requestId != Volatile.Read(ref _latestOpenRequest))
                        throw new OperationCanceledException("Image open request was superseded.", cancellationToken);
                    CvcieFileRevision? fileRevision = isCie ? CvcieFileRevision.Capture(requestedFilePath) : null;
                    WriteableBitmap? srgb = null;
                    if (isCie && preferSrgb)
                    {
                        try
                        {
                            srgb = await CvcieSrgbRenderer.RenderFileForDisplayAsync(requestedFilePath, brightnessMode, referenceWhite,
                                view.Dispatcher, CvRawLayerController.DisplayCacheBudgetBytes, cancellationToken);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            log.Warn($"CVCIE 真彩转换失败，尝试 CVRAW 或 Y 灰度回退：{requestedFilePath}", ex);
                        }
                    }
                    bool usesLuminance = false;
                    WriteableBitmap? displayBitmap = srgb;
                    // Keep the verified selected file stable through publication, even if the display uses an associated source.
                    using FileStream? publicationRead = fileRevision?.OpenRead(requestedFilePath);
                    CvFileViewMetadata? viewMetadata = isCie ? ReadCvFileViewMetadata(requestedFilePath, pointsPath, publicationRead) : null;
                    CvcieDisplaySource? associatedImage = null;
                    CvcieAssociatedSource? associatedSource = null;

                    Task<WriteableBitmap> PrepareStreamedDisplayAsync(MediaHelper.RawDisplayReader readPixels, CVCIEFile header, PixelFormat format)
                        => view.Dispatcher.InvokeAsync(async () =>
                        {
                            VerifyStagingTarget(initialTarget);
                            return await MediaHelper.PrepareRawDisplayAsync(readPixels, header.Cols, header.Rows, format, cancellationToken);
                        }, DispatcherPriority.Normal, cancellationToken).Task.Unwrap();

                    if (isCie && viewMetadata != null)
                    {
                        if (srgb == null)
                        {
                            foreach (var (snapshot, source) in CvRawLayerController.ReadAssociatedSources(requestedFilePath,
                                viewMetadata.Header, loadPixels: true, cancellationToken, streamLargeRaw: true, reusableRawLayout: reusableRawLayout))
                            {
                                if (source.StreamedRaw is { } raw)
                                {
                                    try
                                    {
                                        displayBitmap = await PrepareStreamedDisplayAsync(raw.Pixels.ReadExactly, source.File, raw.Format);
                                    }
                                    catch (IOException error)
                                    {
                                        source.Dispose();
                                        log.Warn($"关联原图不可用：{snapshot.Path}", error);
                                        continue;
                                    }
                                    catch
                                    {
                                        source.Dispose();
                                        throw;
                                    }
                                }
                                associatedSource = snapshot;
                                associatedImage = source;
                                break;
                            }
                        }
                        else
                        {
                            associatedSource = CvRawLayerController.PrepareAssociatedSource(requestedFilePath, viewMetadata.Header,
                                loadPixels: false, out _, cancellationToken);
                        }
                    }
                    (MediaHelper.RawDisplayReader ReadPixels, PixelFormat Format)? stagedRaw = null;
                    (Stream Snapshot, long Offset, int Length)? cachedRawReuse = null;
                    CvcieDisplaySource LoadRaw()
                    {
                        Stream? source = CVFileReadCache.OpenRead(requestedFilePath);
                        try
                        {
                            viewMetadata = ReadCvFileViewMetadata(requestedFilePath, null, source);
                            if (viewMetadata is { } metadata && metadata.Calibration?.CanReplay != true
                                && CvRawLayerController.TryGetStreamedRawFormat(metadata.Header, out PixelFormat format))
                            {
                                CVCIEFile header = metadata.Header;
                                int pixelBytes = checked(header.Cols * header.Rows * (format.BitsPerPixel / 8));
                                if (CvcieDiskPixels.TryGetPayloadOffset(source, header, metadata.HeaderEnd, out long declared) is long payloadStart
                                    && declared == pixelBytes)
                                {
                                    bool reusesBitmap = (header.Cols, header.Rows, format) == reusableRawLayout;
                                    // A visible bitmap can only be filled from a verified contiguous snapshot with no further I/O.
                                    if (reusesBitmap && !CVFileReadCache.TryUseCachedRange(source, payloadStart, pixelBytes, static _ => { }))
                                        return new(rawPixels.Read(source, requestedFilePath));

                                    Stream snapshot = source;
                                    if (reusesBitmap) cachedRawReuse = (snapshot, payloadStart, pixelBytes);
                                    else
                                    {
                                        MediaHelper.RawDisplayReader readPixels = snapshot is FileStream disk
                                            ? new CvcieDiskPixels(disk.SafeFileHandle, payloadStart).ReadExactly : ReadCachedBlock;
                                        stagedRaw = (readPixels, format);
                                    }
                                    var streamed = new CvcieDisplaySource(header);
                                    streamed.TakePixelStream(snapshot);
                                    source = null;
                                    return streamed;

                                    void ReadCachedBlock(Span<byte> destination, long offset, CancellationToken token)
                                    {
                                        // One display writer reads the borrowed snapshot, including after cache replacement.
                                        token.ThrowIfCancellationRequested();
                                        snapshot.Position = checked(payloadStart + offset);
                                        snapshot.ReadExactly(destination);
                                    }
                                }
                            }

                            return new(rawPixels.Read(source, requestedFilePath));
                        }
                        finally { source?.Dispose(); }
                    }
                    bool stagedFloatDisplay = false;
                    async Task<CVCIEFile> LoadLuminanceAsync()
                    {
                        usesLuminance = true;
                        CVCIEFile plane = CvRawLayerController.ReadFileChannel(requestedFilePath, publicationRead!, 1, cancellationToken, out CvcieDiskPixels? pixels);
                        try
                        {
                            if (pixels is not { } source) return plane;
                            int width = plane.Cols;
                            int height = plane.Rows;
                            if (EditableBitmapCopy.ShouldCopyInBackground(width, height, PixelFormats.Gray8.BitsPerPixel))
                            {
                                // Initial Y is never put in the layer cache. Fill the editable display directly.
                                using MediaHelper.PreparedFloatChannelWriter writer = MediaHelper.PrepareFloatChannelWriter(source, width, height, plane.Bpp, cancellationToken);
                                displayBitmap = await view.Dispatcher.InvokeAsync(() =>
                                {
                                    VerifyStagingTarget(initialTarget);
                                    return EditableBitmapCopy.CreateAsync(width, height, 96, 96, PixelFormats.Gray8, null, writer.Write, cancellationToken);
                                }, DispatcherPriority.Normal, cancellationToken).Task.Unwrap();
                                stagedFloatDisplay = true;
                            }
                            else displayBitmap = MediaHelper.RenderFloatChannel(source, width, height, plane.Bpp, cancellationToken);
                            return plane;
                        }
                        catch
                        {
                            plane.Dispose();
                            throw;
                        }
                    }
                    // A successful XYZ render validates the optional source without loading its pixels.
                    using CvcieDisplaySource? displaySource = srgb != null ? null
                        : isRaw ? LoadRaw()
                        : !isCie || viewMetadata == null ? CvRawLayerController.LoadSourceForDisplay(requestedFilePath, out usesLuminance, out displayBitmap, cancellationToken)
                        : associatedImage ?? new(await LoadLuminanceAsync());
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!isCie && !isRaw) viewMetadata = ReadCvFileViewMetadata(requestedFilePath, pointsPath);
                    else if (isCie && viewMetadata != null)
                    {
                        viewMetadata = viewMetadata with
                        {
                            AssociatedSource = associatedSource,
                            ProfileSources = CvcieProfileSource.CreateOptions(requestedFilePath, viewMetadata.Header.Channels,
                                fileRevision!.Value, associatedSource),
                        };
                    }
                    CVCIEFile cVCIEFile = displaySource?.File ?? viewMetadata?.Header
                        ?? throw new InvalidDataException($"CVCIE 文件头无效：{requestedFilePath}");
                    string sourceLayerId = "composite";
                    WriteableBitmap? cieChannelBitmap = null;
                    if (cVCIEFile.Channels >= 3 && !usesLuminance && srgb == null && userSelectedLayer is "red" or "green" or "blue")
                        sourceLayerId = userSelectedLayer;
                    if (isRaw && viewMetadata?.Calibration is { CanReplay: true } calibration)
                    {
                        int cieChannel = userSelectedLayer switch
                        {
                            "cie-x" when calibration.Channels == 3 => 0,
                            "cie-y" => 1,
                            "cie-z" when calibration.Channels == 3 => 2,
                            _ => -1,
                        };
                        try
                        {
                            if (preferSrgb && calibration.Channels == 3)
                            {
                                // The file-open gate owns these RAW pixels until publication. Replay without allocating full XYZ planes.
                                using RawColorMeasurementSource rawColor = new(cVCIEFile, calibration);
                                srgb = await CvcieSrgbRenderer.RenderRawForDisplayAsync(rawColor, brightnessMode, referenceWhite,
                                    view.Dispatcher, CvRawLayerController.DisplayCacheBudgetBytes, cancellationToken);
                                displayBitmap = srgb;
                            }
                            else if (cieChannel >= 0)
                            {
                                using RawColorMeasurementSource rawColor = new(cVCIEFile, calibration);
                                cieChannelBitmap = CvRawLayerController.LoadRawCieChannel(rawColor, cieChannel, cancellationToken);
                                displayBitmap = cieChannelBitmap;
                                sourceLayerId = userSelectedLayer!;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            log.Warn($"CVRAW 色度图层显示失败，回退原图：{requestedFilePath}", ex);
                        }
                    }
                    if (stagedRaw is { } rawDisplay)
                    {
                        displayBitmap = await PrepareStreamedDisplayAsync(rawDisplay.ReadPixels, cVCIEFile, rawDisplay.Format);
                        // Publication callbacks may release the cache synchronously.
                        displaySource!.ReleaseCachedPixelStream();
                    }
                    if (displayBitmap == null && cVCIEFile.Channels == 1 && cVCIEFile.Bpp is 32 or 64)
                    {
                        int width = cVCIEFile.Cols, height = cVCIEFile.Rows;
                        if (displaySource?.Decoded is { } decoded && EditableBitmapCopy.ShouldCopyInBackground(width, height, PixelFormats.Gray8.BitsPerPixel))
                        {
                            Action<IntPtr, int> write = MediaHelper.PrepareDecodedFloatChannelWriter(decoded, cancellationToken);
                            displayBitmap = await view.Dispatcher.InvokeAsync(() =>
                            {
                                VerifyStagingTarget(initialTarget);
                                return EditableBitmapCopy.CreateAsync(width, height, 96, 96, PixelFormats.Gray8, null, write, cancellationToken);
                            }, DispatcherPriority.Normal, cancellationToken).Task.Unwrap();
                            stagedFloatDisplay = true;
                        }
                        else displayBitmap = MediaHelper.RenderFloatChannel(cVCIEFile, cancellationToken, displaySource?.Decoded);
                    }
                    using OpenCvSharp.Mat? loadedMat = displayBitmap == null && !cachedRawReuse.HasValue && displaySource?.Decoded == null
                        ? cVCIEFile.ToMat(showErrors: false) : null;
                    OpenCvSharp.Mat? mat = displayBitmap == null ? displaySource?.Decoded ?? loadedMat : null;
                    if (displayBitmap == null && !cachedRawReuse.HasValue && (mat == null || mat.Empty()))
                        throw new InvalidDataException("The file contains no displayable image pixels.");
                    cancellationToken.ThrowIfCancellationRequested();

                    await view.Dispatcher.InvokeAsync(async () =>
                    {
                        VerifyOpenTarget();
                        WriteableBitmap? editableDisplay = displaySource?.StreamedRaw != null || stagedRaw.HasValue || stagedFloatDisplay
                            || (isRaw && srgb is { IsFrozen: false }) ? displayBitmap : null;
                        (ImageSource? Source, long Revision, long ContentVersion)? stagingTarget =
                            editableDisplay != null || cachedRawReuse.HasValue || (isRaw && (srgb != null || cieChannelBitmap != null)) ? initialTarget : null;
                        if (displayBitmap is { IsFrozen: true } frozen && EditableBitmapCopy.ShouldCopyInBackground(frozen))
                        {
                            editableDisplay = await EditableBitmapCopy.CreateAsync(frozen, cancellationToken);
                        }
                        // Reusing a compatible bitmap avoids allocating a full display buffer.
                        else if (mat != null && MediaHelper.TryGetDisplayPixelFormat(mat.Type(), out var format)
                            && EditableBitmapCopy.ShouldCopyInBackground(mat.Cols, mat.Rows, format.BitsPerPixel)
                            && !MediaHelper.IsCompatibleDisplayBitmap(view.ViewBitmapSource as WriteableBitmap, mat, format))
                        {
                            stagingTarget = (view.ViewBitmapSource, view.ImageRevision, view.ContentVersion);
                            editableDisplay = await mat.PrepareDisplayBitmapAsync(format, cancellationToken);
                        }

                        VerifyStagingTarget(stagingTarget);
                        bool published = false;
                        using var publication = view.BeginImageContentPublication(() => published);
                        int displayWidth = displayBitmap?.PixelWidth ?? mat?.Cols ?? cVCIEFile.Cols;
                        int displayHeight = displayBitmap?.PixelHeight ?? mat?.Rows ?? cVCIEFile.Rows;
                        context.Config.SetImageMetadata(ImageViewPropertyKeys.FileSource, requestedFilePath, nameof(CVRawOpen), "打开器接收到的源文件路径");
                        context.Config.SetImageMetadata(ImageViewPropertyKeys.FileName, Path.GetFileName(requestedFilePath), nameof(CVRawOpen), "当前文件名");
                        context.Config.SetImageMetadata(ImageViewPropertyKeys.ImageWidth, displayWidth, nameof(CVRawOpen), "当前显示位图宽度");
                        context.Config.SetImageMetadata(ImageViewPropertyKeys.ImageHeight, displayHeight, nameof(CVRawOpen), "当前显示位图高度");
                        context.Config.SetImageMetadata(ImageViewPropertyKeys.Rows, displayHeight, nameof(CVRawOpen), "当前 CVCIE 图像行数");
                        context.Config.SetImageMetadata(ImageViewPropertyKeys.Cols, displayWidth, nameof(CVRawOpen), "当前 CVCIE 图像列数");
                        context.Config.SetImageMetadata("CVRawSourceChannel", cVCIEFile.Channels, nameof(CVRawOpen), "CVCIE 文件原始通道数");
                        context.Config.SetImageMetadata("CVRawSourceBpp", cVCIEFile.Bpp, nameof(CVRawOpen), "CVCIE 文件原始位深");
                        context.Config.SetImageMetadata("Gain", cVCIEFile.Gain, nameof(CVRawOpen), "CVCIE 采集增益");
                        context.Config.SetImageMetadata("exp", cVCIEFile.Exp, nameof(CVRawOpen), "CVCIE 曝光数组");
                        context.Config.SetImageMetadata("FileExtType", cVCIEFile.FileExtType, nameof(CVRawOpen), "CVCIE 文件扩展类型");
                        context.Config.SetImageMetadata("srcFileName", cVCIEFile.SrcFileName, nameof(CVRawOpen), "CVCIE 关联源文件名");

                        bool hasRgbLayers = cVCIEFile.Channels >= 3 && (isCie && srgb != null
                            ? associatedSource != null : !usesLuminance);
                        CvRawLayerController? controller = InitializeCvFileView(view, requestedFilePath,
                            srgb != null ? "cie-srgb" : usesLuminance ? "cie-y" : sourceLayerId, hasRgbLayers, viewMetadata, cVCIEFile, fileRevision);
                        VerifyStagingTarget(stagingTarget);
                        if (srgb != null) controller?.CacheSrgb(srgb, brightnessMode, referenceWhite);
                        else if (cieChannelBitmap != null) controller?.CacheLayer(sourceLayerId, cieChannelBitmap, brightnessMode, referenceWhite);

                        WriteableBitmap source;
                        bool preservesView = false;
                        bool cachedPixelsCommitted = false;
                        if (cachedRawReuse is { } rawReuse)
                        {
                            source = (WriteableBitmap)initialTarget.Source!;
                            var bounds = new Int32Rect(0, 0, displayWidth, displayHeight);
                            source.Lock();
                            try
                            {
                                if (!CVFileReadCache.TryUseCachedRange(rawReuse.Snapshot, rawReuse.Offset, rawReuse.Length, pixels =>
                                {
                                    VerifyStagingTarget(initialTarget);
                                    MediaHelper.CopyPackedRawToLockedBitmap(pixels, source);
                                })) throw new InvalidDataException("The cached RAW pixels are no longer available.");

                                cachedPixelsCommitted = true;
                                // Return the cache reference before unlocking or notifying the view.
                                displaySource!.ReleaseCachedPixelStream();
                                source.AddDirtyRect(bounds);
                            }
                            finally { source.Unlock(); }
                            VerifyStagingTarget(initialTarget, checkCancellation: false);
                            preservesView = true;
                        }
                        else if (editableDisplay != null || displayBitmap != null)
                        {
                            source = editableDisplay ?? (displayBitmap!.IsFrozen ? displayBitmap.Clone() : displayBitmap);
                        }
                        else if (view.ViewBitmapSource is WriteableBitmap current && mat!.MatUpdateWriteableBitmap(current))
                        {
                            source = current;
                            preservesView = true;
                        }
                        else
                        {
                            source = mat!.CreateDisplayBitmap();
                        }

                        long revision = view.ImageRevision;
                        long contentVersion = view.ContentVersion;
                        if (preservesView)
                        {
                            int displayChannels = mat?.Channels() ?? cVCIEFile.Channels;
                            int displayDepth = mat == null ? cVCIEFile.Bpp : checked((int)mat.ElemSize1() * 8);
                            int displayStride = checked(displayWidth * displayChannels * (displayDepth / 8));
                            context.Config.SetImageMetadata(ImageViewPropertyKeys.PixelFormat, source.Format, nameof(CVRawOpen), "当前显示位图像素格式");
                            context.Config.SetImageMetadata(ImageViewPropertyKeys.Channel, displayChannels, nameof(CVRawOpen), "当前显示位图通道数");
                            context.Config.SetImageMetadata(ImageViewPropertyKeys.Depth, displayDepth, nameof(CVRawOpen), "当前显示位图位深");
                            context.Config.SetImageMetadata(ImageViewPropertyKeys.Stride, displayStride, nameof(CVRawOpen), "当前显示位图行跨度");
                            context.Config.SetImageMetadata(ImageViewPropertyKeys.DpiX, source.DpiX, nameof(CVRawOpen), "当前 CVCIE 图像水平 DPI");
                            context.Config.SetImageMetadata(ImageViewPropertyKeys.DpiY, source.DpiY, nameof(CVRawOpen), "当前 CVCIE 图像垂直 DPI");
                            // Publish the reused source before revision callbacks observe the update.
                            context.ProcessingContext.Presentation.Publish(source, context.FunctionImage);
                            if (cachedPixelsCommitted) VerifyStagingTarget(initialTarget, checkCancellation: false);
                            else VerifyOpenTarget();
                            var profileSources = context.ProcessingContext.ProfileMeasurementSources;
                            context.CommitSourcePixels(source);
                            VerifyPublishedSource();
                            // The pixel revision invalidates derived sources, including the newly loaded options.
                            context.ProcessingContext.ProfileMeasurementSources = profileSources;
                        }
                        else
                        {
                            view.SetImageSource(source, view.EnableEditorImageServices, configureDefaultLayerController: false);
                            VerifyPublishedSource();
                            view.FitOpenedImage(cancellationToken);
                        }
                        VerifyPublishedSource();
                        view.AttachImageContentCapability(this);
                        VerifyOpenTarget(checkCancellation: !cachedPixelsCommitted);
                        if (controller?.DefaultLayer?.SourceChannelIndex != null)
                            view.ApplySelectedSourceChannel();
                        published = true;

                        void VerifyPublishedSource()
                        {
                            VerifyOpenTarget(checkCancellation: !cachedPixelsCommitted);
                            if (!view.IsCurrentImageRevision(revision + 1) || view.ContentVersion != contentVersion + 1
                                || !ReferenceEquals(view.ViewBitmapSource, source))
                                throw new OperationCanceledException("The target image changed during source publication.", cancellationToken);
                        }
                    }).Task.Unwrap().ConfigureAwait(false);
                    if (stagedRaw.HasValue || cachedRawReuse.HasValue) rawPixels.Clear();
                }, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                log.Error($"打开 CVCIE 图像失败：{requestedFilePath}", ex);
                throw;
            }
            finally { if (gateEntered) _fileOpenGate.Release(); }
        }

        internal void InitializeEmbedded(PoiMeasurementBuffer buffer, ColorCalibrationSnapshot? snapshot, string path, BitmapSource? sourcePixels)
        {
            ReplaceMeasurementBuffer(buffer);
            _probeOptions = CvcieMouseProbeOptions.GetOrCreate(EditorContext.ImageView);
            ShowDateFilePath = false;
            Points.Clear();
            EditorContext.Config.SetOpenerRuntime("IsCVCIE", false, nameof(CalibratedImageCapability), "保留实际图像文件格式");
            EditorContext.Config.SetOpenerRuntime("HasCieMeasurements", true, nameof(CalibratedImageCapability), "当前内容提供校正测量数据");
            EditorContext.Config.SetImageMetadata(RawCalibrationInformationProvider.MetadataKey, snapshot, nameof(CalibratedImageCapability), "图像内嵌的实际校正参数");
            InstallProfileSources(buffer, snapshot);
            if (buffer.RawSource != null)
                EditorContext.ImageView.SetLayerController(CvRawLayerController.CreateCalibratedRaw(EditorContext.ImageView, path, buffer.RawSource,
                    "composite", sourcePixels, includeSrgb: false));
        }

        private void InstallProfileSources(PoiMeasurementBuffer buffer, ColorCalibrationSnapshot? snapshot)
        {
            EmbeddedProfileLifetime profileLifetime = new();
            lock (_bufferSync)
            {
                if (!ReferenceEquals(_measurementBuffer, buffer))
                    throw new OperationCanceledException("The profile source has been retired.");
                _embeddedProfileLifetime = profileLifetime;
            }
            EditorContext.ProcessingContext.ProfileMeasurementSources = EmbeddedImageProfileSource.CreateOptions(buffer, snapshot, profileLifetime);
        }

        public virtual void Activate() => Volatile.Write(ref _activationVersion, EditorContext.ImageView.ContentVersion);

        public virtual void Dispose() => DetachForRetirement(EditorContext.ImageView.ContentVersion)();

        public virtual Action DetachForRetirement(long retirementVersion)
        {
            long activationVersion = Volatile.Read(ref _activationVersion);
            PoiMeasurementBuffer? buffer;
            ImageView? owner;
            EventHandler? cleanup;
            TaskCompletionSource? readersExited = null;
            lock (_bufferSync)
            {
                buffer = _measurementBuffer;
                _measurementBuffer = null;
                _embeddedProfileLifetime?.Retire();
                _embeddedProfileLifetime = null;
                RetireFileMeasurementLocked();
                _probeOptions = null;
                owner = _bufferOwner;
                cleanup = _bufferCleanup;
                _bufferOwner = null;
                _bufferCleanup = null;
                if (buffer != null)
                {
                    readersExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _retiredReaders = _retiredReaders.IsCompleted ? readersExited.Task : Task.WhenAll(_retiredReaders, readersExited.Task);
                }
            }
            if (owner != null && cleanup != null) owner.Config.Cleared -= cleanup;
            void RetireUi()
            {
                // CVRawOpen is reusable. A queued cleanup belongs only to its old activation.
                if (Volatile.Read(ref _activationVersion) != activationVersion) return;
                OnEditorToolsDeactivated(EditorContext);
                if (activationVersion >= 0 && EditorContext.ImageView.ContentVersion == retirementVersion
                    && (EditorContext.ImageView.ImageContentCapability == null || ReferenceEquals(EditorContext.ImageView.ImageContentCapability, this)))
                {
                    EditorContext.Config.SetOpenerRuntime("HasCieMeasurements", false, nameof(CalibratedImageCapability), "内容测量能力已失效");
                    EditorContext.Config.SetOpenerRuntime("IsCVCIE", false, nameof(CalibratedImageCapability), "内容测量能力已失效");
                    EditorContext.ProcessingContext.ProfileMeasurementSources = null;
                }
            }
            return () =>
            {
                try { buffer?.Dispose(); }
                finally
                {
                    readersExited?.TrySetResult();
                    if (EditorContext.ImageView.Dispatcher.CheckAccess()) RetireUi();
                    else _ = EditorContext.ImageView.Dispatcher.BeginInvoke((Action)RetireUi);
                }
            };
        }

    }

    [FileExtension(".cvraw|.cvcie")]
    public record class CVRawOpen(EditorContext EditorContext) : CalibratedImageCapability(EditorContext), IPreparedImageOpen;
}
