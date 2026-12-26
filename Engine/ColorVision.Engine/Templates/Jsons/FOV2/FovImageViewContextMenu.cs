using LocalizedText = global::ColorVision.Engine.EngineLocalization;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Tooling;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.UI;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Templates.Jsons.FOV2
{
    public sealed class FovImageViewOptions : ViewModelBase, IConfig
    {
        private double fovDist = 9410;
        private double cameraDegrees = 74.2;
        private double minimumConfidence = 0.25;
        private FovMeasurementMode measurementMode;
        private double luminanceBoundaryRatio = FovLuminousAreaDetector.DefaultBoundaryRatio;

        [Category("FOV")]
        [DisplayName("参考跨度 (px)")]
        [Description("FovDist 为标定角度对应的像素跨度，默认 9410。请使用同一相机和镜头的标定值。")]
        public double FovDist
        {
            get => fovDist;
            set { fovDist = value; OnPropertyChanged(); }
        }

        [Category("FOV")]
        [DisplayName("标定角度 (°)")]
        [Description("cameraDegrees 为参考跨度对应的标定角度，默认 74.2°，应大于 0° 且小于 180°。")]
        [PropertyEditorType(typeof(CameraDegreesPropertiesEditor))]
        public double CameraDegrees
        {
            get => cameraDegrees;
            set { cameraDegrees = value; OnPropertyChanged(); }
        }

        [Category("FOV")]
        [DisplayName("测量模式")]
        [Description("四角模式保持原有计算。轮廓模式测量中心水平和垂直跨度，四个折角清晰时连接相对折角，否则沿两条中心斜线测量。")]
        public FovMeasurementMode MeasurementMode
        {
            get => measurementMode;
            set { measurementMode = value; OnPropertyChanged(); }
        }

        [Category("发光区定位")]
        [DisplayName("最低可信度")]
        [Description("四角自动定位所需的最低可信度，范围 0 到 1。")]
        [PropertyVisibility(nameof(MeasurementMode), FovMeasurementMode.FourCorners)]
        [Range(0d, 1d)]
        [PropertyEditorType(typeof(SliderPropertiesEditor))]
        public double MinimumConfidence
        {
            get => minimumConfidence;
            set
            {
                minimumConfidence = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.25;
                OnPropertyChanged();
            }
        }

        // Compatibility read only; excluded from the normal FOV options.
        [Browsable(false)]
        public double LuminanceBoundaryRatio
        {
            get => luminanceBoundaryRatio;
            set { luminanceBoundaryRatio = value; OnPropertyChanged(); }
        }
    }

    internal sealed record FovImageViewRunResult
    {
        public FovCalculationResult? Calculation { get; init; }
        public string? Error { get; init; }
        public int TotalTime { get; init; }
    }

    internal sealed record FovImageViewCamera(string Key, string Name)
    {
        internal static FovImageViewCamera? FromIdentity(string? cameraId, string? deviceCode, string? deviceName)
        {
            string? id = cameraId?.Trim();
            string? code = deviceCode?.Trim();
            string? identifier = !string.IsNullOrEmpty(id) ? id : code;
            if (string.IsNullOrEmpty(identifier)) return null;

            string prefix = !string.IsNullOrEmpty(id) ? "camera:" : "device:";
            string name = string.IsNullOrWhiteSpace(deviceName) || string.Equals(deviceName.Trim(), identifier, StringComparison.OrdinalIgnoreCase)
                ? identifier : $"{deviceName.Trim()} ({identifier})";
            return new FovImageViewCamera(prefix + identifier, name);
        }
    }

    internal sealed class FovImageViewCameraOptions : IConfig
    {
        public FovImageViewCameraOptions() { }

        public Dictionary<string, FovImageViewOptions> Overrides { get; internal set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal static class FovImageViewRunner
    {
        private static readonly FovImageViewOptions SessionOptions = new();
        private static readonly FovImageViewCameraOptions SessionCameraOptions = new();
        private static readonly ConditionalWeakTable<ImageView, DeviceCamera> CameraHosts = new();

        internal static void BindCamera(ImageView view, DeviceCamera device) => CameraHosts.AddOrUpdate(view, device);

        internal static FovImageViewCamera? ResolveCamera(ImageView view)
        {
            var source = view.SourceCamera;
            FovImageViewCamera? camera = FovImageViewCamera.FromIdentity(source?.CameraId, source?.DeviceCode, source?.DeviceName);
            if (camera != null) return camera;
            if (!CameraHosts.TryGetValue(view, out DeviceCamera? host)) return null;

            string? cameraId = host.LocalCameraSession.OpenedCameraId;
            if (string.IsNullOrWhiteSpace(cameraId)) cameraId = host.Config.CameraID;
            return FovImageViewCamera.FromIdentity(cameraId, host.Code, host.Config.Name);
        }

        private sealed class OptionsScope(ConfigHandler? config, FovImageViewCamera? camera)
        {
            private readonly FovImageViewCameraOptions? _cameras = camera == null ? null
                : config?.GetRequiredService<FovImageViewCameraOptions>() ?? SessionCameraOptions;

            internal FovImageViewOptions Global { get; } = config?.GetRequiredService<FovImageViewOptions>() ?? SessionOptions;
            internal FovImageViewOptions Current => camera == null ? Global : _cameras!.Overrides.GetValueOrDefault(camera.Key) ?? Global;
            internal string Destination => LocalizedText.Format($"保存到：{camera?.Name ?? LocalizedText.Get("全局")}");
            internal bool IsCurrent => config == null || (ReferenceEquals(Global, config.GetRequiredService<FovImageViewOptions>())
                && (_cameras == null || ReferenceEquals(_cameras, config.GetRequiredService<FovImageViewCameraOptions>())));

            internal bool TrySave(FovImageViewOptions draft, out string error)
            {
                try
                {
                    FovCalculator.ValidateCalibration(draft.FovDist, draft.CameraDegrees);
                }
                catch (ArgumentOutOfRangeException ex)
                {
                    error = ex.Message;
                    return false;
                }
                error = string.Empty;
                return camera == null
                    ? config == null || config.TrySave(draft, out error)
                    : SaveCameraOptions(config, _cameras!, camera.Key, draft, Global, out error);
            }
        }

        internal static AnalysisWorkbenchEditor CreateWorkbenchEditor(EditorContext editor)
        {
            var config = ConfigService.Instance;
            var camera = ResolveCamera(editor.ImageView);
            OptionsScope scope = new(config as ConfigHandler, camera);
            FovImageViewOptions draft = CopyOptions(scope.Current);
            var baseline = OptionValues(scope.Current);
            var globalBaseline = OptionValues(scope.Global);

            bool IsCurrent() => !editor.ProcessingContext.IsDisposed && !editor.ImageView.IsDisplayingPreviousImage
                && string.Equals(camera?.Key, ResolveCamera(editor.ImageView)?.Key, StringComparison.OrdinalIgnoreCase)
                && ReferenceEquals(config, ConfigService.Instance) && scope.IsCurrent
                && baseline.Equals(OptionValues(scope.Current)) && globalBaseline.Equals(OptionValues(scope.Global));

            Task SaveAndRun(AnalysisWorkbenchReport report, RoiRect? roi = null)
            {
                if (!IsCurrent())
                {
                    report(LocalizedText.Get("相机或配置已更新，请重新选择视场角测量。"), true, null);
                    return Task.CompletedTask;
                }
                if (!editor.DrawCanvas.HasImage)
                {
                    report(LocalizedText.Get("请先打开待计算图像。"), true, null);
                    return Task.CompletedTask;
                }
                // A zero-sized native rectangle means the entire image. Never save or measure an invalid selection.
                if (roi is { } area && (editor.ViewBitmapSource is not BitmapSource source ||
                    area.X < 0 || area.Y < 0 || area.Width <= 0 || area.Height <= 0 ||
                    area.X > source.PixelWidth - area.Width || area.Y > source.PixelHeight - area.Height))
                {
                    report(Properties.Resources.VideoCrossGuide_InvalidRoi, true);
                    return Task.CompletedTask;
                }
                long revision = editor.ProcessingContext.ImageRevision;
                var snapshot = CopyOptions(draft);
                if (!scope.TrySave(snapshot, out string error))
                {
                    report(error, true, null);
                    return Task.CompletedTask;
                }
                if (camera == null) CopyOptions(snapshot, scope.Global);
                baseline = OptionValues(snapshot);
                globalBaseline = OptionValues(scope.Global);
                if (!IsCurrent() || !editor.ProcessingContext.IsCurrentImageRevision(revision)) return Task.CompletedTask;
                return RunAsync(editor, roi.GetValueOrDefault(), snapshot, report, IsCurrent);
            }

            return new(draft, scope.Destination, IsCurrent,
                legacy => SaveAndRun((text, warning, details, _) => legacy(text, warning, details)),
                camera == null ? null : () => CopyOptions(scope.Global, draft))
            {
                RunWithMetricsAsync = report => SaveAndRun(report),
                RunWithRectangleAsync = (area, report) => SaveAndRun(report, area)
            };
        }

        private static bool SaveCameraOptions(ConfigHandler? config, FovImageViewCameraOptions current, string key,
            FovImageViewOptions draft, FovImageViewOptions global, out string error)
        {
            error = string.Empty;
            bool inheritsGlobal = OptionValues(draft) == OptionValues(global);
            FovImageViewOptions? existing = current.Overrides.GetValueOrDefault(key);
            if (inheritsGlobal ? existing == null : existing != null && OptionValues(draft) == OptionValues(existing))
                return true;

            var candidate = new FovImageViewCameraOptions { Overrides = new(current.Overrides, StringComparer.OrdinalIgnoreCase) };
            if (inheritsGlobal)
                candidate.Overrides.Remove(key);
            else
                candidate.Overrides[key] = CopyOptions(draft);

            if (config == null)
            {
                current.Overrides = candidate.Overrides;
                return true;
            }
            return config.TrySaveAndPublish(candidate, () => current.Overrides = candidate.Overrides, out error)
                == ConfigSavePublicationStatus.PersistedAndPublished;
        }

        private static FovImageViewOptions CopyOptions(FovImageViewOptions options, FovImageViewOptions? target = null)
        {
            target ??= new();
            target.FovDist = options.FovDist;
            target.CameraDegrees = options.CameraDegrees;
            target.MeasurementMode = options.MeasurementMode;
            target.MinimumConfidence = options.MinimumConfidence;
            target.LuminanceBoundaryRatio = options.LuminanceBoundaryRatio;
            return target;
        }

        private static (double, double, FovMeasurementMode, double) OptionValues(FovImageViewOptions options) =>
            (options.FovDist, options.CameraDegrees, options.MeasurementMode, options.MinimumConfidence);

        private static async Task RunAsync(EditorContext editorContext, RoiRect roi, FovImageViewOptions options,
            AnalysisWorkbenchReport report, Func<bool> isCurrent)
        {
            ImageProcessingContext imageContext = editorContext.ProcessingContext;
            DrawEditorContext drawContext = editorContext.DrawEditorContext;
            long requestId = AlgorithmResultOverlay.BeginRequest(drawContext, AlgorithmResultOverlay.FovTag);
            AlgorithmResultOverlay.ClearTagged(drawContext, AlgorithmResultOverlay.FovTag);

            try
            {
                FovCalculator.ValidateCalibration(options.FovDist, options.CameraDegrees);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                report(ex.Message, true);
                return;
            }

            ImageFrameLease? lease = imageContext.AcquireImageFrame();
            if (lease == null)
            {
                report(LocalizedText.Get("请先打开待计算图像。"), true);
                return;
            }

            double fovDist = options.FovDist;
            double cameraDegrees = options.CameraDegrees;
            double minimumConfidence = options.MinimumConfidence;
            FovMeasurementMode mode = options.MeasurementMode;
            long revision = lease.Revision;
            FovImageViewRunResult result = await Task.Run(() =>
            {
                Stopwatch stopwatch = Stopwatch.StartNew();
                try
                {
                    FovCalculationResult calculation;
                    using (lease)
                    {
                        calculation = FovCalculator.DetectAndCalculate(
                            lease.Image,
                            roi,
                            fovDist,
                            cameraDegrees,
                            mode,
                            minimumConfidence);
                    }
                    stopwatch.Stop();
                    int totalTime = checked((int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue));
                    return new FovImageViewRunResult
                    {
                        Calculation = calculation,
                        TotalTime = totalTime
                    };
                }
                catch (Exception ex)
                {
                    stopwatch.Stop();
                    return new FovImageViewRunResult
                    {
                        Error = ex.Message,
                        TotalTime = checked((int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue))
                    };
                }
            });
            if (imageContext.IsDisposed || !imageContext.IsCurrentImageRevision(revision)
                || !AlgorithmResultOverlay.IsCurrentRequest(drawContext, AlgorithmResultOverlay.FovTag, requestId)
                || !isCurrent()) return;
            if (result.Calculation == null)
            {
                report(result.Error ?? LocalizedText.Get("FOV 计算失败。"), true);
                return;
            }
            var measurement = result.Calculation.Measurement;
            FovOverlayRenderer.Render(imageContext, drawContext, measurement);
            report(BuildResultMessage(result), false, metrics:
            [
                new("HorizontalFieldOfViewAngle", measurement.DirectionalHorizontalFovDegrees, "°"),
                new("VerticalFieldOfViewAngle", measurement.DirectionalVerticalFovDegrees, "°"),
                new("DiagonalFieldOfViewAngle", measurement.DiagonalFovDegrees, "°"),
                new("H_Fov", measurement.HorizontalFovDegrees, "°"), new("V_FOV", measurement.VerticalFovDegrees, "°"),
                new("LB-RT", measurement.LeftDownToRightUpDegrees, "°"), new("LT-RB", measurement.LeftUpToRightDownDegrees, "°")
            ]);
        }

        internal static string BuildResultMessage(FovImageViewRunResult result)
        {
            FovMeasurement measurement = result.Calculation?.Measurement
                ?? throw new InvalidOperationException("FOV result is missing a measurement.");
            var (first, second, mode) = (measurement.Mode, result.Calculation.UsedContourCorners) switch
            {
                (FovMeasurementMode.FourCorners, _) => ("LB-RT", "LT-RB", "四角"),
                (_, true) => ("轮廓折角 LB-RT", "轮廓折角 LT-RB", "轮廓（D 为两条折角连线的角度均值）"),
                _ => ("中心斜向 /", "中心斜向 \\", "轮廓（D 为两条中心斜线的角度均值）")
            };
            return string.Join(Environment.NewLine,
            [
                $"HorizontalFieldOfViewAngle: {measurement.DirectionalHorizontalFovDegrees:F4}",
                $"VerticalFieldOfViewAngle: {measurement.DirectionalVerticalFovDegrees:F4}",
                $"DiagonalFieldOfViewAngle: {measurement.DiagonalFovDegrees:F4}",
                string.Empty,
                $"H_Fov{(measurement.Boundary == null ? "" : "（轮廓横向包络）")}: {measurement.HorizontalFovDegrees:F4}",
                $"V_FOV{(measurement.Boundary == null ? "" : "（轮廓纵向包络）")}: {measurement.VerticalFovDegrees:F4}",
                $"{first}: {measurement.LeftDownToRightUpDegrees:F4}",
                $"{second}: {measurement.LeftUpToRightDownDegrees:F4}",
                string.Empty,
                $"FovDist: {measurement.FovDist:G12}",
                $"cameraDegrees: {measurement.CameraDegrees:G12}",
                $"{(measurement.Mode == FovMeasurementMode.CurvedBoundary ? "最弱弧边缘对比度（参考）" : "定位可信度")}: {result.Calculation!.Detection?.Confidence?.ToString("F3") ?? "N/A"}",
                $"测量模式: {mode}",
                $"边界来源: {result.Calculation!.BoundaryMode}",
                $"耗时: {result.TotalTime} ms"
            ]);
        }

    }

    public sealed class CMFovV2(EditorContext editorContext) : IIEditorToolContextMenu, IAnalysisWorkbenchProvider
    {
        internal const string ActionId = "FOV2.Local";

        public AnalysisWorkbenchEditor? CreateWorkbenchEditor(string actionId) =>
            actionId == ActionId ? FovImageViewRunner.CreateWorkbenchEditor(editorContext) : null;

        public List<MenuItemMetadata> GetContextMenuItems() =>
        [
            new MenuItemMetadata
            {
                OwnerGuid = AlgorithmMenuGroups.FieldGeometry.Id,
                GuidId = ActionId,
                Order = 1,
                Header = ColorVision.ImageEditor.Properties.Resources.Algorithm_FieldOfView + "...",
                Command = new RelayCommand(_ => editorContext.OpenWorkbench(WorkbenchMode.Analysis, ActionId))
            }
        ];
    }

    public sealed class DVCMFovV2 : IDVContextMenu
    {
        private readonly EditorContext _editor;

        public DVCMFovV2(EditorContext editorContext, ImageViewConfig config) => _editor = editorContext;

        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.FieldGeometry;
        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            var item = _editor.CreateRectangleAnalysisItem(CMFovV2.ActionId, ColorVision.ImageEditor.Properties.Resources.Algorithm_FieldOfView + "...", obj);
            return item == null ? [] : [item];
        }
    }
}
