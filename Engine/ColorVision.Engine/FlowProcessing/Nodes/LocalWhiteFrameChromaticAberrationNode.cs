using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;

namespace ColorVision.Engine.FlowProcessing.Nodes;

[STNode("Flow_LocalAlgorithms", "白框横向色差", CategoryOrder = 9910, NodeOrder = 82)]
[FlowEngineLib.FlowNodeDocumentation("从黑底白框彩色图像测量三通道左右线位和同侧红蓝分离（支持曲边非四边形与搜索区域）。",
    Usage = "连接相机取图、寻找发光区或加载原始彩色图片；可选配置搜索区域关注点或固定 ROI。填写实测参考跨度和角度后输出视场角；两项为零时仅输出像素。",
    TopicId = "algorithms.white-frame-chromatic-aberration")]
public sealed class LocalWhiteFrameChromaticAberrationNode : LocalFlowNodeBase
{
    // The algorithm result master table stores at most 16 characters in version.
    public static string ResultVersion => "LcaV1";
    private sealed record ExecutionCapture(WhiteFrameChromaticAberrationParameters Parameters, string PoiTemplate, Int32Rect SearchRegion, bool UseCameraOpticalCenter);

    private WhiteFrameChromaticAberrationParameters parameters = new();
    private string searchTemplate = string.Empty;
    private Int32Rect searchRegion = Int32Rect.Empty;
    private bool useCameraOpticalCenter = true;

    [Category("测量")]
    [STNodeProperty("水平测量线位置", "按完整图像高度归一化，0.5 为图像中央。搜索区域须包含此线。", true)]
    public double HorizontalAxis
    {
        get => parameters.HorizontalAxis;
        set { parameters.HorizontalAxis = value; OnPropertyChanged(); }
    }

    [Category("测量")]
    [STNodeProperty("最小线条对比度", "峰值相对背景的最小满量程比例。", true)]
    public double MinimumContrast
    {
        get => parameters.MinimumContrast;
        set { parameters.MinimumContrast = value; OnPropertyChanged(); }
    }

    [Category("搜索区域"), PropertyEditorType(typeof(PoiTemplatePropertiesEditor))]
    [STNodeProperty("搜索区域关注点", "寻找发光区写入的 POI 模板，每次运行读取最新区域，优先于固定搜索区域。", true)]
    public string SearchRegionPoiTemplate
    {
        get => searchTemplate;
        set { searchTemplate = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(HasSearchRegionPoi)); }
    }

    [Browsable(false)]
    public bool HasSearchRegionPoi => !string.IsNullOrWhiteSpace(SearchRegionPoiTemplate);

    [PropertyVisibility(nameof(HasSearchRegionPoi), true)]
    [Category("搜索区域")]
    [STNodeProperty("搜索区域", "固定像素 ROI；0,0,0,0 使用整图。", true, DescriptorType = typeof(Int32RectNodePropertyDescriptor))]
    public Int32Rect SearchRegion
    {
        get => searchRegion;
        set { searchRegion = value; OnPropertyChanged(); }
    }

    [Category("角度标定")]
    [STNodeProperty("参考跨度 (px)", "填写对应当前相机、镜头和分辨率的标定。跨度和参考角均为零时仅输出像素。", true)]
    public double FovDist
    {
        get => parameters.FovDist;
        set { parameters.FovDist = value; OnPropertyChanged(); }
    }

    [Category("角度标定"), PropertyEditorType(typeof(CameraDegreesPropertiesEditor))]
    [STNodeProperty("参考视场角 (°)", "与参考跨度成对设置。", true)]
    public double CameraDegrees
    {
        get => parameters.CameraDegrees;
        set { parameters.CameraDegrees = value; OnPropertyChanged(); }
    }

    [Category("角度标定")]
    [STNodeProperty("标定图像宽度 (px)", "取得参考跨度时的原图宽度。宽度变化时保留像素结果，0 兼容旧流程。", true)]
    public int CalibrationImageWidth
    {
        get => parameters.CalibrationImageWidth;
        set { parameters.CalibrationImageWidth = value; OnPropertyChanged(); }
    }

    [Category("角度标定")]
    [STNodeProperty("优先使用相机标定光心", "开启后按采集帧的硬件裁切起点及翻转方向换算水平光轴。无可用光心时使用手动值。", true)]
    public bool UseCameraOpticalCenter
    {
        get => useCameraOpticalCenter;
        set { useCameraOpticalCenter = value; OnPropertyChanged(); }
    }

    [Category("角度标定")]
    [STNodeProperty("水平光轴位置", "标定光轴的 X 坐标除以（图像宽度 − 1），0.5 为水平中央。", true)]
    public double OpticalCenterX
    {
        get => parameters.OpticalCenterX;
        set { parameters.OpticalCenterX = value; OnPropertyChanged(); }
    }

    [Category("通道标定")]
    [STNodeProperty("纯红图 B/R", "可选的线性 RAW 实测串扰系数，扣除暗场后计算。默认 0。", true)]
    public double RedIntoBlue
    {
        get => parameters.RedIntoBlue;
        set { parameters.RedIntoBlue = value; OnPropertyChanged(); }
    }

    [Category("通道标定")]
    [STNodeProperty("纯蓝图 R/B", "可选的线性 RAW 实测串扰系数，扣除暗场后计算。默认 0。", true)]
    public double BlueIntoRed
    {
        get => parameters.BlueIntoRed;
        set { parameters.BlueIntoRed = value; OnPropertyChanged(); }
    }

    public LocalWhiteFrameChromaticAberrationNode() : base("白框横向色差", "LocalWhiteFrameChromaticAberration", "WhiteFrameChromaticAberration") { }

    protected override string GetCompactSummaryValue()
    {
        if ((FovDist == 0) != (CameraDegrees == 0)) return "角度标定不完整";
        return FovDist > 0 && CameraDegrees > 0 ? $"{FovDist:0.#} px / {CameraDegrees:0.##}°" : "仅像素(未标定角度)";
    }

    protected override object CaptureExecutionParameters(CVStartCFC action) => new ExecutionCapture(
        new WhiteFrameChromaticAberrationParameters
        {
            HorizontalAxis = HorizontalAxis, MinimumContrast = MinimumContrast, FovDist = FovDist,
            CameraDegrees = CameraDegrees, OpticalCenterX = OpticalCenterX, CalibrationImageWidth = CalibrationImageWidth,
            RedIntoBlue = RedIntoBlue, BlueIntoRed = BlueIntoRed
        },
        SearchRegionPoiTemplate.Trim(),
        SearchRegion,
        UseCameraOpticalCenter);

    protected override string BuildRunPayload(CVStartCFC action)
    {
        var captured = GetExecutionParameters<ExecutionCapture>(action);
        return JsonConvert.SerializeObject(new
        {
            ServiceName = NodeName, action.SerialNumber, captured.Parameters,
            SearchRegionPoiTemplate = captured.PoiTemplate, captured.SearchRegion, captured.UseCameraOpticalCenter
        });
    }

    internal static double ResolveOpticalCenterX(LocalFrameMetadata metadata, double configuredNormalizedX, bool preferCameraOpticalCenter, out bool usedCameraCenter)
    {
        usedCameraCenter = false;
        if (!preferCameraOpticalCenter || metadata.Width <= 1 || metadata.Acquisition?.OpticalCenter is not { } center || !double.IsFinite(center.X))
            return configuredNormalizedX;
        double px = center.X;
        if (metadata.Acquisition.SensorRoi is { } roi && (roi.X != 0 || roi.Y != 0 || roi.Width != 0 || roi.Height != 0))
        {
            if (roi.Width != metadata.Width || roi.Height != metadata.Height || roi.X < 0 || roi.Y < 0)
                return configuredNormalizedX;
            px -= roi.X;
        }
        if (metadata.FlipMode is CVImageFlipMode.Y or CVImageFlipMode.XY)
            px = metadata.Width - 1 - px;
        double normalized = px / (metadata.Width - 1);
        usedCameraCenter = normalized is >= 0.05 and <= 0.95;
        return usedCameraCenter ? normalized : configuredNormalizedX;
    }

    internal static void ValidateSettingsOrThrow(WhiteFrameChromaticAberrationParameters settings)
    {
        if ((settings.FovDist == 0) != (settings.CameraDegrees == 0))
            throw new InvalidOperationException("参考跨度 (px) 与参考视场角 (°) 必须成对填写，或同时设为 0 仅输出像素分离。");
        var validation = settings.Validate();
        if (!validation.IsValid)
            throw new InvalidOperationException("白框色差参数未通过校验：" + string.Join("；", validation.Issues.Select(issue => issue.Message)));
    }

    protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
    {
        var captured = GetExecutionParameters<ExecutionCapture>(action);
        var settings = captured.Parameters;
        ValidateSettingsOrThrow(settings);
        var endpoint = LocalFlowResultPersistence.ResolveEndpoint(action);
        LocalFlowFrame? ownedFrame = null;
        try
        {
            if (!TryGetCurrentInputImageFrame(action, out int sourceId, out int resultType, out LocalFlowFrame? frame))
            {
                string? file = ResolveFallbackImageFile(endpoint, sourceId, resultType);
                ownedFrame = LocalFrameFileService.Load(file ?? throw new FileNotFoundException("找不到可测量的彩色原图。"));
                ownedFrame.MasterId = sourceId;
                frame = ownedFrame;
            }

            using var lease = frame.Acquire();
            if (!lease.HasRaw || lease.IsBufferFlipFailed(LocalFrameBufferKind.CvRaw))
                throw new InvalidOperationException("当前图像缺少 RAW 或其方向变换失败。");

            double resolvedCenterX = ResolveOpticalCenterX(lease.Metadata, settings.OpticalCenterX, captured.UseCameraOpticalCenter, out bool usedCameraCenter);
            var effectiveSettings = new WhiteFrameChromaticAberrationParameters
            {
                HorizontalAxis = settings.HorizontalAxis, MinimumContrast = settings.MinimumContrast,
                FovDist = settings.FovDist, CameraDegrees = settings.CameraDegrees,
                CalibrationImageWidth = settings.CalibrationImageWidth, OpticalCenterX = resolvedCenterX,
                RedIntoBlue = settings.RedIntoBlue, BlueIntoRed = settings.BlueIntoRed
            };
            RoiRect roi = LocalFindLuminousAreaNode.ResolveRoi(
                captured.PoiTemplate.Length == 0 ? captured.SearchRegion : LocalPoiSearchRegionResolver.Load(captured.PoiTemplate, endpoint),
                lease.Metadata.Width, lease.Metadata.Height);
            RectangleAlgorithmRoi? algorithmRoi = roi.Width == 0 ? null : new(roi.X, roi.Y, roi.Width, roi.Height);

            var timer = Stopwatch.StartNew();
            using AlgorithmResult result = LocalFlowImageAlgorithmAdapter.ExecuteRawAsync(lease,
                AlgorithmInvocation.Create(DisplayMetrologyIds.WhiteFrameChromaticAberration, effectiveSettings, algorithmRoi),
                cancellationToken: action.RuntimeResources.StopToken).AsTask().GetAwaiter().GetResult();
            action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
            if (result.Status != AlgorithmResultStatus.Succeeded)
                throw new InvalidOperationException(string.Join("；", result.Failures.Select(failure => failure.Message)));
            var data = result.Artifacts.OfType<AlgorithmStructuredDataArtifact>().Single(artifact => artifact.Schema == WhiteFrameChromaticAberrationResult.Schema);
            var measurement = data.Data.Deserialize<WhiteFrameChromaticAberrationResult>(AlgorithmJson.Options)
                ?? throw new InvalidDataException("白框色差结果缺失。");
            if (action.PersistResults)
            {
                if (endpoint == null) throw new InvalidOperationException("保存白框色差需要已连接的流程数据库。");
                int masterId = LocalFlowResultPersistence.SaveAlgorithmResultWithDetails<DetailCommonModel>(action,
                    ViewResultAlgType.WhiteFrameChromaticAberration, null, "LocalWhiteFrameChromaticAberration",
                    frame.ResolveResultImageFilePath(), null, ZIndex, (int)Math.Min(timer.ElapsedMilliseconds, int.MaxValue),
                    new
                    {
                        SourceMasterId = lease.MasterId, lease.FrameId, Settings = effectiveSettings,
                        SearchRegionPoiTemplate = captured.PoiTemplate, SearchRegion = roi,
                        UsedCameraOpticalCenter = usedCameraCenter
                    },
                    id => [new DetailCommonModel { PId = id, ResultJson = data.Data.GetRawText() }], endpoint, ResultVersion);
                action.MasterValue(null, masterId, (int)ViewResultAlgType.WhiteFrameChromaticAberration);
                ResultMessageBus.Default.PublishPersisted(ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty,
                    "WhiteFrameChromaticAberration", action.SerialNumber, NodeID, ZIndex, masterId, (int)ViewResultAlgType.WhiteFrameChromaticAberration, endpoint);
            }

            if (ownedFrame != null)
            {
                action.SetCurrentFrame(ownedFrame);
                ownedFrame = null;
            }
            string message = measurement.LeftSeparationDegrees.HasValue
                ? "Finish"
                : "已测得像素分离，当前无匹配的角度标定（ARVR 角度判定需成对填写参考跨度与参考视场角）。";
            return new() { Data = measurement, Message = string.Join(" ", new[] { message }.Concat(measurement.QualityWarnings)) };
        }
        finally { ownedFrame?.Dispose(); }
    }

    private static string? ResolveFallbackImageFile(MySqlConnectedEndpoint? endpoint, int sourceId, int resultType)
    {
        if (endpoint == null || sourceId <= 0)
            throw new InvalidOperationException("请连接相机取图、寻找发光区或“加载图片”节点以取得彩色原图。");
        if (resultType is (int)CVCommCore.CVResultType.Camera_Img or (int)CVCommCore.CVResultType.Algorithm_Calibration)
        {
            var source = MeasureImgResultDao.ReadResult(endpoint, sourceId)
                ?? throw new InvalidOperationException($"找不到输入图像记录 {sourceId}。");
            return new[] { source.RawFile, source.FileUrl }.FirstOrDefault(IsReadableRawOrColorFile);
        }
        if (resultType == (int)ViewResultAlgType.FindLightArea)
        {
            using var db = endpoint.CreateDbClient();
            var lightArea = db.Queryable<AlgResultMasterModel>().InSingle(sourceId)
                ?? throw new InvalidOperationException($"找不到上游发光区记录 {sourceId}。");
            return IsReadableRawOrColorFile(lightArea.ImgFile) ? lightArea.ImgFile : null;
        }
        throw new InvalidOperationException("请连接相机取图、寻找发光区或“加载图片”节点以取得彩色原图。");
    }

    private static bool IsReadableRawOrColorFile(string? path)
        => !string.IsNullOrWhiteSpace(path) && File.Exists(path)
            && !string.Equals(Path.GetExtension(path), ".cvcie", StringComparison.OrdinalIgnoreCase);
}
