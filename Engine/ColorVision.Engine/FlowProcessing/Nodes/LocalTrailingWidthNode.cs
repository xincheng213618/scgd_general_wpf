using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.TrailingWidth;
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
using System.Windows;

namespace ColorVision.Engine.FlowProcessing.Nodes;

[STNode("Flow_LocalAlgorithms", "方块拖尾宽度", CategoryOrder = 9910, NodeOrder = 83)]
[FlowEngineLib.FlowNodeDocumentation("按列均值测量黑底亮方块左右边缘的 30%～80% 拖尾宽度。",
    Usage = "连接相机取图或加载图片。默认测量 3×3 方块，保留边缘外的暗背景。ARVRPro 解析需要流程保存结果。",
    Processing = "按行从左到右编号。默认在每块中央 50% 高度按列求均值，测量左右两侧最接近局部峰值 30% 和 80% 的两列间距。",
    Notes = "使用未缩放的原图，单位为原图像素。缺块、边缘截断或过渡不完整时流程失败，不保存部分点位。")]
public sealed class LocalTrailingWidthNode : LocalFlowNodeBase
{
    private sealed record Settings(TrailingWidthParameters Parameters, Int32Rect SearchRegion);
    private readonly TrailingWidthParameters parameters = new();
    private Int32Rect searchRegion;

    public LocalTrailingWidthNode() : base("方块拖尾宽度", "LocalTrailingWidth", "TrailingWidth") { }

    [Category("图案"), STNodeProperty("行数", "方块阵列行数。", true)]
    public int Rows { get => parameters.Rows; set { parameters.Rows = value; OnPropertyChanged(); } }

    [Category("图案"), STNodeProperty("列数", "方块阵列列数。", true)]
    public int Columns { get => parameters.Columns; set { parameters.Columns = value; OnPropertyChanged(); } }

    [Category("图案"), STNodeProperty("搜索区域", "原图矩形，0,0,0,0 使用全图。", true, DescriptorType = typeof(Int32RectNodePropertyDescriptor))]
    public Int32Rect SearchRegion { get => searchRegion; set { searchRegion = value; OnPropertyChanged(); } }

    [Category("测量"), STNodeProperty("最小信号跨度", "满量程比例，仅用于亮块定位与有效性检查。", true)]
    public double MinimumContrast { get => parameters.MinimumContrast; set { parameters.MinimumContrast = value; OnPropertyChanged(); } }

    [Category("测量"), STNodeProperty("中央取样高度比例", "0.5 表示取方块中央一半高度计算列均值。", true)]
    public double SampleHeightRatio { get => parameters.SampleHeightRatio; set { parameters.SampleHeightRatio = value; OnPropertyChanged(); } }

    [Category("测量"), STNodeProperty("测量通道", "灰度图取唯一通道，彩色图 B=0、G=1、R=2。", true)]
    public int Channel { get => parameters.Channel; set { parameters.Channel = value; OnPropertyChanged(); } }

    [Category("测量"), STNodeProperty("输入解码指数", "线性原图用 1。", true)]
    public double DecodeExponent { get => parameters.DecodeExponent; set { parameters.DecodeExponent = value; OnPropertyChanged(); } }

    protected override string GetCompactSummaryValue() => $"{Rows}×{Columns}  30%–80%";

    protected override object CaptureExecutionParameters(CVStartCFC action) => new Settings(new()
    {
        Rows = Rows, Columns = Columns, MinimumContrast = MinimumContrast, SampleHeightRatio = SampleHeightRatio,
        Channel = Channel, DecodeExponent = DecodeExponent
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
                var path = ResolveRawImageFile(endpoint, sourceId, resultType) ?? throw new FileNotFoundException("找不到可测量拖尾的原图。");
                ownedFrame = LocalFrameFileService.Load(path);
                ownedFrame.MasterId = sourceId;
                frame = ownedFrame;
            }

            using var lease = frame.Acquire();
            if (!lease.HasRaw || lease.IsBufferFlipFailed(LocalFrameBufferKind.CvRaw))
                throw new InvalidOperationException("拖尾测量需要方向变换正常的 RAW 原图。");
            var roi = LocalFindLuminousAreaNode.ResolveRoi(settings.SearchRegion, lease.Metadata.Width, lease.Metadata.Height);
            RectangleAlgorithmRoi? rectangle = roi.Width == 0 ? null : new(roi.X, roi.Y, roi.Width, roi.Height);
            var invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.TrailingWidth, settings.Parameters, rectangle);
            var timer = Stopwatch.StartNew();
            var token = action.RuntimeResources.StopToken;
            using var result = LocalFlowImageAlgorithmAdapter.ExecuteRawAsync(lease, invocation, cancellationToken: token).AsTask().GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (result.Status != AlgorithmResultStatus.Succeeded)
                throw new InvalidOperationException(string.Join("；", result.Failures.Select(f => f.Message)));
            var data = result.Artifacts.OfType<AlgorithmStructuredDataArtifact>().Single(a => a.Schema == TrailingWidthMeasurement.Schema);
            string json = data.Data.GetRawText();
            var measurement = TrailingWidthHistory.Parse(json);
            if (action.PersistResults)
            {
                if (endpoint == null) throw new InvalidOperationException("保存拖尾测量需要已连接的流程数据库。");
                int masterId = LocalFlowResultPersistence.SaveAlgorithmResultWithDetails<DetailCommonModel>(action,
                    ViewResultAlgType.TrailingWidth, null, "LocalTrailingWidth", frame.ResolveResultImageFilePath(),
                    lease.Metadata.DeviceCode, ZIndex, (int)Math.Min(timer.ElapsedMilliseconds, int.MaxValue),
                    new { SourceMasterId = lease.MasterId, lease.FrameId, settings.Parameters, SearchRegion = roi },
                    id => [new DetailCommonModel { PId = id, ResultJson = json }], endpoint, TrailingWidthHistory.Version);
                action.MasterValue(null, masterId, (int)ViewResultAlgType.TrailingWidth);
                ResultMessageBus.Default.PublishPersisted(ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty,
                    "TrailingWidth", action.SerialNumber, NodeID, ZIndex, masterId, (int)ViewResultAlgType.TrailingWidth, endpoint);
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
