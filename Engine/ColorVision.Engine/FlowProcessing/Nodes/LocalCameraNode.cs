using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.PropertyEditor;
using ColorVision.FileIO;
using System.Diagnostics;
using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.CameraRunParam;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Results;
using ColorVision.Themes.Controls;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.Repeat;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace ColorVision.Engine.FlowProcessing.Nodes
{
    public enum LocalCameraFocusMode { FocusDisabled, FineFocus, FullFocus }

    internal sealed class LocalCameraNodeResultData
    {
        public string FrameId { get; init; } = string.Empty;
        public int TotalTime { get; init; }
        public int CaptureTime { get; init; }
        public int CalibrationTime { get; init; }
        public string FlipMode { get; init; } = "None";
        public bool FlipApplied { get; init; }
        public bool FlipDeferred { get; init; }
        public int SaveTime { get; init; }
        public string CalibrationBackend { get; init; } = "None";
        public int MasterId { get; init; }
        public int MasterResultType { get; init; } = 100;
        public string? MasterValue { get; init; }
        public bool HasRaw { get; init; }
        public bool HasCie { get; init; }
        public string? CvRawFilePath { get; init; }
        public string? CvCieFilePath { get; init; }
    }

    [STNode("Flow_LocalDevices", "相机取图", CategoryOrder = 9900, NodeOrder = 10)]
    [FlowNodeDocumentation(
        "Flow_LocalCamera_Summary",
        Usage = "Flow_LocalCamera_Usage",
        Processing = "Flow_LocalCamera_Processing",
        Notes = "Flow_LocalCamera_Notes")]
    public sealed class LocalCameraNode : LocalDeviceFlowNodeBase, IRepeatParameterNode, ILocalFocusNode
    {
        private sealed record CameraExecutionParameters(DeviceCamera Device, CameraRunParam CameraParameters, CalibrationParam? Calibration,
            CVImageFlipMode FlipMode, string? AutoExposureConfiguration, bool AutoConnect, bool SaveFiles, string CalibTempName,
            LocalCameraFocusMode FocusMode, string? AutoFocusTemplateName, LocalAutoFocusSettings? AutoFocus, MySqlConnectedEndpoint? DatabaseEndpoint)
        {
            public bool IsAutoExp => AutoExposureConfiguration != null;
        }
        private const int CameraMasterResultType = 100;
        private readonly Func<LocalCameraCaptureRequest, bool, LocalCameraCaptureResult> captureCamera;
        private string _CalibTempName = string.Empty;
        private float _ExpTime = 100;
        private float _Gain;
        private int _AvgCount = 1;
        private bool _AutoConnect = true;
        private bool _IsAutoExp;
        private string _AutoExposureJson = string.Empty;
        private LocalCameraFocusMode focusMode;
        private string autoFocusJson = string.Empty;
        private bool pendingLegacyIndex;
        private bool _SaveFiles = true;
        private CVImageFlipMode _FlipMode = CVImageFlipMode.None;

        [Category("本地相机")]
        [STNodeProperty("曝光时间(ms)", "本次取图使用的曝光时间；三通道相机的 R/G/B 使用相同值", true)]
        public float ExpTime { get => _ExpTime; set { _ExpTime = value; OnPropertyChanged(); } }

        [Category("本地相机")]
        [STNodeProperty("增益", "本次取图使用的相机增益", true)]
        public float Gain { get => _Gain; set { _Gain = value; OnPropertyChanged(); } }

        [Category("本地相机")]
        [STNodeProperty("平均次数", "单次流程执行中用于平均的采集次数，最小为 1", true)]
        public int AvgCount { get => _AvgCount; set { _AvgCount = value; OnPropertyChanged(); } }

        [Category("本地相机")]
        [STNodeProperty("校正模板", "取图时使用的校正模板；为空时只输出 CVRAW", true)]
        [PropertyEditorType(typeof(CalibrationTemplatePropertiesEditor))]
        public string CalibTempName { get => _CalibTempName; set { _CalibTempName = value ?? string.Empty; OnPropertyChanged(); } }

        [Category("本地相机")]
        [STNodeProperty("自动连接", "执行取图前，相机未连接时按设备当前配置自动尝试连接", true)]
        public bool AutoConnect { get => _AutoConnect; set { _AutoConnect = value; OnPropertyChanged(); } }

        [Category("本地相机")]
        [STNodeProperty("自动曝光", "启用相机本地自动曝光", true)]
        public bool IsAutoExp { get => _IsAutoExp; set { _IsAutoExp = value; OnPropertyChanged(); } }

        [Category("本地相机")]
        [STNodeProperty("自动曝光参数", "查看设备参数，或为本节点设置独立的自动曝光参数。", true)]
        [PropertyVisibility(nameof(IsAutoExp))]
        [PropertyEditorType(typeof(LocalAutoExposurePropertiesEditor))]
        public string AutoExposureJson { get => _AutoExposureJson; set { _AutoExposureJson = value ?? string.Empty; OnPropertyChanged(); } }

        [Browsable(false), JsonIgnore]
        public bool ShowFocusMode => FocusMode != LocalCameraFocusMode.FocusDisabled || SupportsAutoFocus;

        [Browsable(false), JsonIgnore]
        public bool ShowFocusSource => FocusMode != LocalCameraFocusMode.FocusDisabled && SupportsAutoFocus;

        private bool SupportsAutoFocus => ServiceManager.Current?.DeviceServices.OfType<DeviceCamera>()
            .Any(camera => string.Equals(camera.Code, DeviceCode, StringComparison.Ordinal) && GetMotorConfig(camera).IsUseMotor) == true;

        [Category("本地相机")]
        [PropertyVisibility(nameof(ShowFocusMode))]
        [STNodeProperty("Flow_LocalCamera_FocusMode", "Flow_LocalCamera_FocusModeHint", true)]
        public LocalCameraFocusMode FocusMode
        {
            get => focusMode;
            set
            {
                focusMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowFocusMode));
                OnPropertyChanged(nameof(ShowFocusSource));
            }
        }

        // Hidden fields are read from pre-migration canvases. A node override is independent of the device.
        [Browsable(false), STNodeProperty("Focus_Edit_UseDevice", "", false, true)]
        public bool UseLocalAutoFocus { get; set; }

        [Browsable(false), STNodeProperty("AutoFocusTemplate", "", false, true)]
        public string AutoFocusTemplateName { get; set; } = string.Empty;

        string? ILocalFocusNode.LegacyFocusName
        {
            get => UseLocalAutoFocus ? null : AutoFocusTemplateName;
            set => AutoFocusTemplateName = value ?? string.Empty;
        }

        [Category("本地相机")]
        [PropertyVisibility(nameof(ShowFocusSource))]
        [PropertyEditorType(typeof(LocalAutoFocusPropertiesEditor))]
        [STNodeProperty("Focus_Edit_Title", "默认跟随设备。修改后应用，参数将随流程保存。", true)]
        public string AutoFocusJson
        {
            get => autoFocusJson;
            set
            {
                autoFocusJson = value ?? string.Empty;
                pendingLegacyIndex = false;
                if (!string.IsNullOrEmpty(autoFocusJson)) AutoFocusTemplateName = string.Empty;
                OnPropertyChanged();
            }
        }

        public override void OnLoadNode(Dictionary<string, byte[]> data)
        {
            base.OnLoadNode(data);
            if (UseLocalAutoFocus) AutoFocusTemplateName = string.Empty;
            pendingLegacyIndex = FocusMode != LocalCameraFocusMode.FocusDisabled && !UseLocalAutoFocus &&
                !data.ContainsKey(nameof(AutoFocusJson)) && string.IsNullOrWhiteSpace(AutoFocusTemplateName);
            if (FocusMode != LocalCameraFocusMode.FocusDisabled)
                LocalFlowFocus.Import(this, pendingLegacyIndex);
        }

        protected override void OnSaveNode(Dictionary<string, byte[]> data)
        {
            base.OnSaveNode(data);
            // Keep a deferred legacy index distinguishable from a new, explicit "follow device" selection.
            if (pendingLegacyIndex) data.Remove(nameof(AutoFocusJson));
        }

        [Category("本地相机")]
        [STNodeProperty("保存文件", "启用时保存 CVRAW，写入完成后继续；关闭时仅保留缓存。数据库记录始终先写入，后续色度参数沿用此设置。", true)]
        public bool SaveFiles { get => _SaveFiles; set { _SaveFiles = value; OnPropertyChanged(); } }

        [Category("本地相机")]
        [STNodeProperty("图像翻转", "X=上下翻转，Y=左右镜像，XY=180°（不支持 90°/270°旋转）。空间/普通校正始终先执行，再翻转校正后的 RAW；色度保留参数供下游按需计算。未选择校正模板时保留方向配置，等待下游本地校正后应用；POI 使用最终方向的坐标。", true)]
        public CVImageFlipMode FlipMode { get => _FlipMode; set { _FlipMode = value; OnPropertyChanged(); } }

        [JsonIgnore]
        [CommandDisplay("相机管理", Order = -100)]
        [Description("打开本地相机管理窗口，并与当前节点同步取图参数")]
        public RelayCommand OpenLocalCameraManagerCommand { get; }

        [JsonIgnore]
        [CommandDisplay("缓存管理", Order = -90)]
        [Description("查看校正文件与图像文件缓存，并统一释放内存")]
        public RelayCommand OpenLocalCalibrationCacheManagerCommand { get; }

        public LocalCameraNode() : this(LocalCameraCaptureService.Capture)
        {
        }

        internal LocalCameraNode(Func<LocalCameraCaptureRequest, bool, LocalCameraCaptureResult> captureCamera) : base("相机取图", "Camera", "GetData")
        {
            this.captureCamera = captureCamera;
            OpenLocalCameraManagerCommand = new RelayCommand(_ => OpenLocalCameraManager());
            OpenLocalCalibrationCacheManagerCommand = new RelayCommand(_ => LocalCalibrationCacheManagerWindow.OpenWindow());
            PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(DeviceCode)) return;
                OnPropertyChanged(nameof(ShowFocusMode));
                OnPropertyChanged(nameof(ShowFocusSource));
            };
            SelectFirstAvailableDevice<DeviceCamera>();
        }

        protected override string GetCompactSummaryValue() => $"{ExpTime:0.###} ms";

        private void OpenLocalCameraManager()
        {
            DeviceCamera? device = ServiceManager.GetInstance().DeviceServices.OfType<DeviceCamera>()
                .FirstOrDefault(camera => string.Equals(camera.Code, DeviceCode, StringComparison.Ordinal));
            if (device == null)
            {
                MessageBox1.Show(Application.Current.GetActiveWindow(), $"找不到本地相机设备：{DeviceCode}", "ColorVision");
                return;
            }

            device.OpenLocalCameraWindow(this);
        }

        public IReadOnlyList<RepeatParameterDefinition> GetRepeatParameters() => new[]
        {
            new RepeatParameterDefinition(nameof(ExpTime), "曝光时间", "ms", ExpTime, minimum: float.Epsilon, maximum: float.MaxValue,
                unavailableReason: IsAutoExp ? "请先关闭相机节点的自动曝光，再设置逐轮曝光。" : null),
            new RepeatParameterDefinition(nameof(AvgCount), "平均次数", "次", AvgCount, isInteger: true, minimum: 1, maximum: int.MaxValue)
        };

        protected override object CaptureExecutionParameters(CVStartCFC action)
        {
            DeviceCamera device = ServiceManager.GetInstance().DeviceServices.OfType<DeviceCamera>()
                .FirstOrDefault(camera => string.Equals(camera.Code, DeviceCode, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"找不到本地相机设备：{DeviceCode}");
            CameraRunParam cameraParameters = BuildCameraParameters(action);
            CalibrationParam? calibration = ResolveCalibration(device);
            if (CalibrationGroupGainResolver.TryResolve(calibration, device.PhyCamera?.VisualChildren.OfType<GroupResource>() ?? Enumerable.Empty<GroupResource>(), out float calibrationGain, out _))
                cameraParameters.Gain = calibrationGain;
            string? autoExposureConfiguration = IsAutoExp
                ? LocalCameraAutoExposure.BuildDeviceConfiguration(device.DisplayConfig, AutoExposureJson)
                : null;
            LocalCameraFocusMode mode = FocusMode;
            var (focus, templateName) = ResolveAutoFocus(device, mode);
            MySqlConnectedEndpoint? endpoint = action.PersistResults ? LocalFlowResultPersistence.ResolveEndpoint(action) : null;
            return new CameraExecutionParameters(device, cameraParameters, calibration, FlipMode, autoExposureConfiguration,
                AutoConnect, SaveFiles, CalibTempName, mode, templateName, focus, endpoint);
        }

        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
        {
            var stopToken = action.RuntimeResources.StopToken;
            CameraExecutionParameters parameters = GetExecutionParameters<CameraExecutionParameters>(action);
            DeviceCamera device = parameters.Device;
            CameraRunParam cameraParameters = parameters.CameraParameters;
            CalibrationParam? calibration = parameters.Calibration;
            MySqlConnectedEndpoint? endpoint = action.PersistResults ? parameters.DatabaseEndpoint : null;
            LocalCameraCaptureResult capture = captureCamera(new LocalCameraCaptureRequest
            {
                Device = device,
                CameraParameters = cameraParameters,
                Calibration = calibration,
                FlipMode = parameters.FlipMode,
                IsAutoExposure = parameters.IsAutoExp,
                AutoExposureConfiguration = parameters.AutoExposureConfiguration,
                AutoFocus = parameters.AutoFocus,
                SaveFiles = false,
                ColorOutput = LocalColorCalibrationOutput.Deferred,
                Stop = stopToken
            }, parameters.AutoConnect);

            LocalFlowFrame frame = capture.Frame;
            try
            {
                // A native capture may finish after the workflow has stopped.
                stopToken.ThrowIfCancellationRequested();
                frame.CvRawFilePath = LocalFrameFileService.CreateCapturePath(device.Config.FileServerCfg.DataBasePath, device.Code, frame.Metadata);
                Stopwatch saveTimer = Stopwatch.StartNew();
                LocalFrameFileService.SaveCapture(frame, frame.CvRawFilePath, parameters.SaveFiles ? CVFileSaveMode.Synchronous : CVFileSaveMode.MemoryOnly);
                int saveTime = checked((int)Math.Min(saveTimer.ElapsedMilliseconds, int.MaxValue));
                stopToken.ThrowIfCancellationRequested();
                MeasureResultImgModel persistedResult = FlowNodeTiming.Run("PersistResult", () => LocalCameraResultService.SaveFlowModel(
                    action, ZIndex, frame, capture, cameraParameters, calibration, parameters.IsAutoExp, endpoint));
                stopToken.ThrowIfCancellationRequested();
                int masterId = persistedResult.Id;
                frame.MasterId = masterId;
                action.SetCurrentFrame(frame);
                LocalFlowFrame currentFrame = frame;
                frame = null!;
                stopToken.ThrowIfCancellationRequested();
                action.MasterValue(null, masterId, CameraMasterResultType);
                if (parameters.AutoFocus != null)
                    device.PublishLocalPreview(currentFrame, persistedResult, forceDisplay: false, databaseEndpoint: endpoint);
                FlowNodeTiming.Run("PublishResult", () => ResultMessageBus.Default.Publish(new ResultMessage(ResultRoutes.Camera, ResultKinds.Image,
                    device.Code, OperatorCode, action.SerialNumber, NodeID, ZIndex, new ResultReference(masterId, CameraMasterResultType),
                    persistedResult, databaseEndpoint: endpoint)));
                LocalCameraNodeResultData result = new()
                {
                    FrameId = currentFrame.FrameId.ToString("N"),
                    TotalTime = checked(capture.TotalTimeMs + saveTime),
                    CaptureTime = capture.CaptureTimeMs,
                    CalibrationTime = capture.CalibrationTimeMs,
                    FlipMode = currentFrame.Metadata.FlipMode.ToString(),
                    FlipApplied = currentFrame.IsFlipApplied,
                    FlipDeferred = currentFrame.Metadata.FlipMode != CVImageFlipMode.None && !currentFrame.Metadata.IsMirrorReady,
                    SaveTime = saveTime,
                    CalibrationBackend = capture.CalibrationBackend,
                    MasterId = masterId,
                    HasRaw = currentFrame.HasRaw,
                    HasCie = currentFrame.HasCie,
                    CvRawFilePath = NullIfEmpty(currentFrame.CvRawFilePath),
                    CvCieFilePath = NullIfEmpty(currentFrame.CvCieFilePath)
                };
                return new LocalNodeExecutionResult { Data = result };
            }
            finally
            {
                frame?.Dispose();
            }
        }

        protected override string BuildRunPayload(CVStartCFC action)
        {
            CameraExecutionParameters parameters = GetExecutionParameters<CameraExecutionParameters>(action);
            return JsonConvert.SerializeObject(new { ServiceName = NodeName, DeviceCode = parameters.Device.Code, EventName = OperatorCode,
                action.SerialNumber, parameters.CameraParameters.ExpTime, parameters.CameraParameters.Gain, parameters.CameraParameters.AvgCount,
                parameters.CalibTempName, parameters.FlipMode, parameters.AutoConnect, parameters.IsAutoExp, parameters.AutoExposureConfiguration,
                parameters.FocusMode, parameters.AutoFocusTemplateName, parameters.SaveFiles, AllowAcceleration = true });
        }

        internal CameraRunParam BuildCameraParameters(CVStartCFC? action = null)
        {
            if (action != null)
                foreach (RepeatParameterDefinition definition in GetRepeatParameters())
                {
                    double value = ResolveRepeatParameter(action, definition.Key, double.NaN);
                    if (!double.IsNaN(value) && !definition.TryValidate(value, out string error)) throw new InvalidOperationException(error);
                }
            float exposure = action == null ? ExpTime : checked((float)ResolveRepeatParameter(action, nameof(ExpTime), ExpTime));
            int average = action == null ? AvgCount : checked((int)ResolveRepeatParameter(action, nameof(AvgCount), AvgCount));
            if (!float.IsFinite(exposure) || exposure <= 0)
                throw new InvalidOperationException("曝光时间必须大于 0。");
            if (!float.IsFinite(Gain) || Gain < 0)
                throw new InvalidOperationException("增益不能小于 0。");
            if (average < 1)
                throw new InvalidOperationException("平均次数必须大于或等于 1。");

            var cameraParameters = new CameraRunParam
            {
                Gain = Gain,
                AvgCount = average
            };
            cameraParameters.SetAllExposure(exposure);
            return cameraParameters;
        }

        private CalibrationParam? ResolveCalibration(DeviceCamera device)
        {
            if (string.IsNullOrWhiteSpace(CalibTempName)) return null;
            return device.PhyCamera?.CalibrationParams.FirstOrDefault(item => string.Equals(item.Key, CalibTempName, StringComparison.Ordinal))?.Value
                ?? throw new InvalidOperationException($"找不到校正模板：{CalibTempName}");
        }

        private (LocalAutoFocusSettings? Settings, string? TemplateName) ResolveAutoFocus(DeviceCamera device, LocalCameraFocusMode mode)
        {
            if (mode == LocalCameraFocusMode.FocusDisabled) return (null, null);
            if (!Enum.IsDefined(mode)) throw new InvalidOperationException("本地相机取图的聚焦方式无效。");
            MotorConfig motor = GetMotorConfig(device);
            if (!motor.IsUseMotor)
                throw new InvalidOperationException("所选相机未启用电机，请在取图节点关闭聚焦或选择支持聚焦的相机。");

            LocalFlowFocus.Import(this, pendingLegacyIndex);
            if (pendingLegacyIndex) throw new InvalidOperationException(EngineLocalization.Get("Focus_Edit_Missing"));
            string? name = ((ILocalFocusNode)this).LegacyFocusName;
            var settings = LocalFlowFocus.Resolve(device, AutoFocusJson, name, mode == LocalCameraFocusMode.FineFocus);
            return (settings, string.IsNullOrWhiteSpace(name) ? null : name);
        }

        private static MotorConfig GetMotorConfig(DeviceCamera device) => device.PhyCamera?.Config.MotorConfig ?? device.Config.MotorConfig;

        private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
