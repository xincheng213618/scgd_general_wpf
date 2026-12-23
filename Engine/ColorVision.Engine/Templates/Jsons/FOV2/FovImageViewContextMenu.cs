using LocalizedText = global::ColorVision.Engine.EngineLocalization;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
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
using System.Windows;
using System.Windows.Controls;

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
        [DisplayName("FovDist")]
        [Description("FOV 计算系数，默认 9410；应与当前相机及镜头标定一致。")]
        public double FovDist
        {
            get => fovDist;
            set { fovDist = value; OnPropertyChanged(); }
        }

        [Category("FOV")]
        [DisplayName("cameraDegrees")]
        [Description("相机镜头有效像素范围对应的标定角度，默认 74.2，范围 0 到 180 度。")]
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

        public static void ShowOptions(EditorContext editorContext, RoiRect roi)
        {
            DrawEditorContext drawContext = editorContext.DrawEditorContext;
            AlgorithmResultOverlay.InvalidateRequest(drawContext, AlgorithmResultOverlay.FovTag);
            AlgorithmResultOverlay.ClearTagged(drawContext, AlgorithmResultOverlay.FovTag);

            FovImageViewCamera? camera = ResolveCamera(editorContext.ImageView);
            PropertyEditorWindow window = CreateOptionsEditor(ConfigService.Instance as ConfigHandler, camera,
                () => string.Equals(camera?.Key, ResolveCamera(editorContext.ImageView)?.Key, StringComparison.OrdinalIgnoreCase));
            window.Owner = editorContext.OwnerWindow;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.Submitted += (_, _) => _ = RunAsync(editorContext, roi, (FovImageViewOptions)window.Config);
            window.ShowDialog();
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

        internal static PropertyEditorWindow CreateOptionsEditor(ConfigHandler? config, FovImageViewCamera? camera = null, Func<bool>? isCurrentCamera = null)
        {
            OptionsScope scope = new(config, camera);
            FovImageViewOptions options = camera == null ? scope.Global : CopyOptions(scope.Current);
            PropertyEditorWindow window = new(options, PropertyEditorEditMode.Transactional)
            {
                Title = $"{ColorVision.ImageEditor.Properties.Resources.Algorithm_FieldOfView} · {scope.Destination}"
            };
            if (camera != null)
                window.ConfigureResetToDefaults(LocalizedText.Get("恢复到全局"), () => scope.Global);

            window.Submitting += (_, args) =>
            {
                if (isCurrentCamera?.Invoke() == false || !scope.IsCurrent)
                {
                    args.Cancel = true;
                    args.ErrorMessage = LocalizedText.Get("配置已更新，请重新打开参数窗口。");
                    return;
                }

                // Save the working copy before the editor commits it to the live options.
                if (!scope.TrySave((FovImageViewOptions)window.EditConfig, out string error))
                {
                    args.Cancel = true;
                    args.ErrorMessage = error;
                }
            };
            return window;
        }

        internal static AnalysisWorkbenchEditor CreateWorkbenchEditor(EditorContext editor)
        {
            var config = ConfigService.Instance;
            var camera = ResolveCamera(editor.ImageView);
            OptionsScope scope = new(config as ConfigHandler, camera);
            FovImageViewOptions draft = CopyOptions(scope.Current);
            var baseline = OptionValues(scope.Current);
            var globalBaseline = OptionValues(scope.Global);

            bool IsCurrent() => !editor.ProcessingContext.IsDisposed
                && string.Equals(camera?.Key, ResolveCamera(editor.ImageView)?.Key, StringComparison.OrdinalIgnoreCase)
                && ReferenceEquals(config, ConfigService.Instance) && scope.IsCurrent
                && baseline.Equals(OptionValues(scope.Current)) && globalBaseline.Equals(OptionValues(scope.Global));

            Task SaveAndRun(AnalysisWorkbenchReport report)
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
                return RunAsync(editor, default, snapshot, report, IsCurrent);
            }

            return new(draft, scope.Destination, IsCurrent,
                legacy => SaveAndRun((text, warning, details, _) => legacy(text, warning, details)),
                camera == null ? null : () => CopyOptions(scope.Global, draft)) { RunWithMetricsAsync = SaveAndRun };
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
            AnalysisWorkbenchReport? report = null, Func<bool>? isCurrent = null)
        {
            ImageProcessingContext imageContext = editorContext.ProcessingContext;
            DrawEditorContext drawContext = editorContext.DrawEditorContext;
            long requestId = AlgorithmResultOverlay.BeginRequest(drawContext, AlgorithmResultOverlay.FovTag);
            AlgorithmResultOverlay.ClearTagged(drawContext, AlgorithmResultOverlay.FovTag);

            void ShowResult(string message, string title, bool failed)
            {
                if (report != null) report(message, failed, null);
                else MessageBox.Show(editorContext.OwnerWindow, message, title, MessageBoxButton.OK,
                    failed ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }

            try
            {
                FovCalculator.ValidateCalibration(options.FovDist, options.CameraDegrees);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                ShowResult(ex.Message, LocalizedText.Get("FOV 参数无效"), true);
                return;
            }

            ImageFrameLease? lease = imageContext.AcquireImageFrame();
            if (lease == null)
            {
                ShowResult(LocalizedText.Get("请先打开待计算图像。"), LocalizedText.Get("FOV 计算"), true);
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
                || isCurrent?.Invoke() == false) return;
            if (result.Calculation == null)
            {
                ShowResult(result.Error ?? LocalizedText.Get("FOV 计算失败。"), LocalizedText.Get("FOV 计算"), true);
                return;
            }
            var measurement = result.Calculation.Measurement;
            Render(imageContext, drawContext, measurement);
            if (report == null) ShowResult(BuildResultMessage(result), LocalizedText.Get("FOV 计算结果"), false);
            else report(BuildResultMessage(result), false, metrics:
            [
                new("HorizontalFieldOfViewAngle", measurement.DirectionalHorizontalFovDegrees, "°"),
                new("VerticalFieldOfViewAngle", measurement.DirectionalVerticalFovDegrees, "°"),
                new("DiagonalFieldOfViewAngle", measurement.DiagonalFovDegrees, "°"),
                new("H_Fov", measurement.HorizontalFovDegrees, "°"), new("V_FOV", measurement.VerticalFovDegrees, "°"),
                new("LB-RT", measurement.LeftDownToRightUpDegrees, "°"), new("LT-RB", measurement.LeftUpToRightDownDegrees, "°")
            ]);
        }

        internal static void Render(ImageProcessingContext imageContext, DrawEditorContext drawContext, FovMeasurement measurement)
        {
            FovOverlayRenderer.Render(imageContext, drawContext, measurement);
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
        private const string ActionId = "FOV2.Local";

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
                Command = new RelayCommand(_ => FovImageViewRunner.ShowOptions(editorContext, new RoiRect()))
            }
        ];
    }

    public sealed class DVCMFovV2(EditorContext editorContext, ImageViewConfig config) : IDVContextMenu
    {
        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.FieldGeometry;

        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            if (obj is not IRectangle rectangle) return Array.Empty<MenuItem>();
            double scaleX = GetDipToPixelScale(config.GetProperties<double>(ImageViewPropertyKeys.DpiX));
            double scaleY = GetDipToPixelScale(config.GetProperties<double>(ImageViewPropertyKeys.DpiY));
            double left = Math.Floor(rectangle.Rect.Left * scaleX);
            double top = Math.Floor(rectangle.Rect.Top * scaleY);
            double right = Math.Ceiling(rectangle.Rect.Right * scaleX);
            double bottom = Math.Ceiling(rectangle.Rect.Bottom * scaleY);
            if (!double.IsFinite(left) || !double.IsFinite(top) || !double.IsFinite(right) || !double.IsFinite(bottom)
                || left < 0 || top < 0 || right > int.MaxValue || bottom > int.MaxValue || right <= left || bottom <= top)
                return Array.Empty<MenuItem>();
            RoiRect roi = new((int)left, (int)top, (int)(right - left), (int)(bottom - top));
            MenuItem item = new() { Header = ColorVision.ImageEditor.Properties.Resources.Algorithm_FieldOfView + "..." };
            item.Click += (_, _) => FovImageViewRunner.ShowOptions(editorContext, roi);
            return new[] { item };
        }

        private static double GetDipToPixelScale(double dpi) =>
            double.IsFinite(dpi) && dpi > 0 ? dpi / 96 : 1;
    }
}
