using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.LineGhost;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;

namespace ColorVision.Engine.FlowProcessing.Nodes;

[STNode("Flow_LocalAlgorithms", "五点重影检测（线图）", CategoryOrder = 9910, NodeOrder = 84)]
[FlowEngineLib.FlowNodeDocumentation("方块、圆点仅定位。分离时测质心间距，重叠时增强并拟合线条。",
    Usage = "横线、竖线各用一个取图步骤。搜索区域须覆盖全部五点及检测框，ARVRPro 解析需要保存结果。",
    Processing = "优先使用已校正或可从 RAW 恢复的亮度 Y。无校正时取灰度或彩色图的 G 通道，解码指数固定为 1。左上、右上、中心、左下、右下依次输出。竖线测 X 方向间距，横线测 Y 方向间距。0 px 表示未分辨出稳定副线。",
    Notes = "单位为原图像素，检测框宽高设为 0 时按线长估计。缺点、截断或不稳定时失败。")]
public sealed class LocalLineGhostNode : LocalFlowNodeBase
{
    private sealed record Settings(LineGhostParameters Parameters, Int32Rect SearchRegion);
    private readonly LineGhostParameters parameters = new();
    private Int32Rect searchRegion;

    public LocalLineGhostNode() : base("五点重影检测（线图）", "LocalLineGhost", "Ghost") { }

    [Category("图案"), STNodeProperty("搜索区域", "包含五个检测框的原图矩形，0,0,0,0 使用全图。", true, DescriptorType = typeof(Int32RectNodePropertyDescriptor))]
    public Int32Rect SearchRegion { get => searchRegion; set { searchRegion = value; OnPropertyChanged(); } }

    [Category("图案"), STNodeProperty("检测框宽度 (px)", "每个测点的检测宽度，0 自动，手动至少 9 px。", true)]
    public int BoxWidth { get => parameters.BoxWidth; set { parameters.BoxWidth = value; OnPropertyChanged(); } }

    [Category("图案"), STNodeProperty("检测框高度 (px)", "每个测点的检测高度，0 自动，手动至少 9 px。", true)]
    public int BoxHeight { get => parameters.BoxHeight; set { parameters.BoxHeight = value; OnPropertyChanged(); } }

    [Category("测量"), STNodeProperty("最小原像对比度", "原像与背景的最小差值。校正 Y 按搜索区峰值与背景的差值取比例，未校正图按满量程取比例。", true)]
    public double MinimumContrast { get => parameters.MinimumContrast; set { parameters.MinimumContrast = value; OnPropertyChanged(); } }

    [Browsable(false), STNodeProperty("副峰最小突出度比例", "仅保留旧流程配置，测量时不按主副峰亮度比例筛选。", false, true)]
    public double MinimumProminence { get => parameters.MinimumProminence; set { parameters.MinimumProminence = value; OnPropertyChanged(); } }

    [Browsable(false), STNodeProperty("测量通道", "兼容旧流程。无校正的彩色图固定取 G。", false, true)]
    public int Channel { get => parameters.Channel; set { } }

    [Browsable(false), STNodeProperty("输入解码指数", "兼容旧流程。解码指数固定为 1。", false, true)]
    public double DecodeExponent { get => parameters.DecodeExponent; set { } }

    protected override string GetCompactSummaryValue() => BoxWidth == 0 && BoxHeight == 0 ? "五点 · 自动框" : $"五点 · {BoxWidth}×{BoxHeight}";

    protected override object CaptureExecutionParameters(CVStartCFC action) => new Settings(new()
    {
        BoxWidth = BoxWidth, BoxHeight = BoxHeight, MinimumContrast = MinimumContrast
    }, SearchRegion);

    protected override string BuildRunPayload(CVStartCFC action) =>
        JsonConvert.SerializeObject(new { ServiceName = NodeName, action.SerialNumber, Settings = GetExecutionParameters<Settings>(action) });

    protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
    {
        var settings = GetExecutionParameters<Settings>(action);
        bool hasFrame = TryGetCurrentInputImageFrame(action, out int sourceId, out int resultType, out var frame);
        var endpoint = action.PersistResults || !hasFrame ? LocalFlowResultPersistence.ResolveEndpoint(action) : null;
        LocalFlowFrame? ownedFrame = null;
        try
        {
            if (frame == null)
            {
                string path = ResolveLuminanceOrRawImageFile(action, endpoint, sourceId, resultType);
                ownedFrame = LocalFrameFileService.Load(path);
                ownedFrame.MasterId = sourceId;
                frame = ownedFrame;
            }

            using var lease = frame.Acquire();
            var roi = LocalFindLuminousAreaNode.ResolveRoi(settings.SearchRegion, lease.Metadata.Width, lease.Metadata.Height);
            RectangleAlgorithmRoi? rectangle = roi.Width == 0 ? null : new(roi.X, roi.Y, roi.Width, roi.Height);
            var invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.LineGhost, settings.Parameters, rectangle);
            var timer = Stopwatch.StartNew();
            var token = action.RuntimeResources.StopToken;
            using var result = LocalFlowImageAlgorithmAdapter.ExecuteLuminanceOrRawAsync(lease, invocation, cancellationToken: token).AsTask().GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (result.Status != AlgorithmResultStatus.Succeeded)
                throw new InvalidOperationException(string.Join("；", result.Failures.Select(f => f.Message)));
            var data = result.Artifacts.OfType<AlgorithmStructuredDataArtifact>().Single(a => a.Schema == LineGhostMeasurement.Schema);
            string json = data.Data.GetRawText();
            var measurement = LineGhostHistory.Parse(json);
            if (action.PersistResults)
            {
                if (endpoint == null) throw new InvalidOperationException("保存五点重影测量需要已连接的流程数据库。");
                int masterId = LocalFlowResultPersistence.SaveAlgorithmResultWithDetails<DetailCommonModel>(action,
                    ViewResultAlgType.Ghost, null, "LocalLineGhost", frame.ResolveResultImageFilePath(),
                    lease.Metadata.DeviceCode, ZIndex, (int)Math.Min(timer.ElapsedMilliseconds, int.MaxValue),
                    new { SourceMasterId = lease.MasterId, lease.FrameId, settings.Parameters, SearchRegion = roi },
                    id => [new DetailCommonModel { PId = id, ResultJson = json }], endpoint, LineGhostHistory.Version);
                action.MasterValue(null, masterId, (int)ViewResultAlgType.Ghost);
                ResultMessageBus.Default.PublishPersisted(ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty,
                    "Ghost", action.SerialNumber, NodeID, ZIndex, masterId, (int)ViewResultAlgType.Ghost, endpoint);
            }
            if (ownedFrame != null)
            {
                action.SetCurrentFrame(ownedFrame);
                ownedFrame = null;
            }
            return new() { Data = measurement };
        }
        finally { ownedFrame?.Dispose(); }
    }
}
