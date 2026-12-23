using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.TrailingWidth;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;

namespace ColorVision.Engine.FlowProcessing.Nodes;

[STNode("Flow_LocalAlgorithms", "方块拖尾宽度", CategoryOrder = 9910, NodeOrder = 83)]
[FlowEngineLib.FlowNodeDocumentation("分别测量黑底亮方块上、下、左、右四边的拖尾宽度。",
    Usage = "图像必接 IN_IMG。先选择搜索区域关注点，才会显示布点 POI (Re)。选择布点模板后按模板点序映射测量。未选布点或只手填矩形时按行列自动找块，默认 3×3。ARVRPro 解析需要流程保存结果。",
    Processing = "优先使用已校正或可从 RAW 恢复的亮度 Y。无校正时取灰度或彩色图的 G 通道，解码指数固定为 1。默认取中央 50% 高度按列求均值测左右，取中央 50% 宽度按行求均值测上下。低、高阈值分别为对应剖面峰值的 0.3、0.8 倍，可调整。每边取两个阈值最近像素的间距。",
    Notes = "使用未缩放的原图，单位为原图像素。缺块、边缘截断或过渡不完整时流程失败，不保存部分点位。")]
public sealed class LocalTrailingWidthNode : LocalFlowNodeBase
{
    private sealed record Settings(TrailingWidthParameters Parameters, Int32Rect SearchRegion, string SearchRegionPoiTemplate, string PoiTemplateName);
    private readonly TrailingWidthParameters parameters = new();
    private Int32Rect searchRegion;
    private string searchRegionPoiTemplate = string.Empty;
    private string poiTemplateName = string.Empty;

    public LocalTrailingWidthNode() : base("方块拖尾宽度", "LocalTrailingWidth", "TrailingWidth", "IN_IMG") { }

    public override void OnLoadNode(Dictionary<string, byte[]> dic)
    {
        base.OnLoadNode(dic);
        // Older nodes could retain an inactive, hidden Re template after the rectangle was cleared.
        if (!dic.ContainsKey(nameof(SearchRegionPoiTemplate)) && !HasSearchRegion)
            PoiTemplateName = string.Empty;
    }

    [PropertyVisibility(nameof(HasPoiTemplate), true)]
    [Category("图案"), STNodeProperty("行数", "自动找块时填写实际行数，范围 1～16。使用布点 POI 时忽略。", true)]
    public int Rows { get => parameters.Rows; set { parameters.Rows = value; OnPropertyChanged(); } }

    [PropertyVisibility(nameof(HasPoiTemplate), true)]
    [Category("图案"), STNodeProperty("列数", "自动找块时填写实际列数，范围 1～16。使用布点 POI 时忽略。", true)]
    public int Columns { get => parameters.Columns; set { parameters.Columns = value; OnPropertyChanged(); } }

    [Category("搜索区域"), PropertyEditorType(typeof(PoiTemplatePropertiesEditor))]
    [STNodeProperty("搜索区域关注点", "选择一个矩形或有序四角点模板后显示布点 POI (Re)。每次运行读取最新外接矩形。留空时使用手填区域或全图自动找块。", true)]
    public string SearchRegionPoiTemplate
    {
        get => searchRegionPoiTemplate;
        set
        {
            searchRegionPoiTemplate = value ?? string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSearchRegionPoi));
            OnPropertyChanged(nameof(HasSearchRegion));
            OnPropertyChanged(nameof(HasPoiTemplate));
        }
    }

    [Browsable(false)]
    public bool HasSearchRegionPoi => !string.IsNullOrWhiteSpace(SearchRegionPoiTemplate);

    [PropertyVisibility(nameof(HasSearchRegionPoi), true)]
    [Category("搜索区域"), STNodeProperty("搜索区域", "按行列自动找块的范围，填写原图 X、Y、宽、高。全 0 表示整图。指定矩形时请包含完整方块和外围暗背景。", true, DescriptorType = typeof(Int32RectNodePropertyDescriptor))]
    public Int32Rect SearchRegion
    {
        get => searchRegion;
        set
        {
            searchRegion = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSearchRegion));
        }
    }

    [Browsable(false)]
    public bool HasSearchRegion => HasSearchRegionPoi || (SearchRegion.Width > 0 && SearchRegion.Height > 0);

    [PropertyVisibility(nameof(HasSearchRegionPoi))]
    [Category("搜索区域"), PropertyEditorType(typeof(PoiTemplatePropertiesEditor))]
    [STNodeProperty("布点 POI (Re)", "每个亮块中心放一个点、圆或矩形。将模板参考四角或整个画布映射到搜索区域关注点确定的矩形。按模板点序测量，留空按行列自动找块。", true)]
    public string PoiTemplateName
    {
        get => poiTemplateName;
        set { poiTemplateName = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(HasPoiTemplate)); }
    }

    [Browsable(false)]
    public bool HasPoiTemplate => HasSearchRegionPoi && !string.IsNullOrWhiteSpace(PoiTemplateName);

    [Category("测量"), STNodeProperty("低阈值比例", "相对于对应剖面峰值，默认 0.3，须大于 0 且小于高阈值比例。", true)]
    public double LowRatio { get => parameters.LowRatio; set { parameters.LowRatio = value; OnPropertyChanged(); } }

    [Category("测量"), STNodeProperty("高阈值比例", "相对于对应剖面峰值，默认 0.8，须大于低阈值比例且不超过 1。", true)]
    public double HighRatio { get => parameters.HighRatio; set { parameters.HighRatio = value; OnPropertyChanged(); } }

    [Category("测量"), STNodeProperty("最小信号跨度", "定位亮块和检查信号用。校正图按亮度跨度取比例，未校正图按满量程取比例。误检暗杂点时可适当调高，过高会漏掉暗块。", true)]
    public double MinimumContrast { get => parameters.MinimumContrast; set { parameters.MinimumContrast = value; OnPropertyChanged(); } }

    [Category("测量"), STNodeProperty("中央取样比例", "0.5 表示测左右时取中央一半高度，测上下时取中央一半宽度。取样越窄，参与平均的像素越少。", true)]
    public double SampleHeightRatio { get => parameters.SampleHeightRatio; set { parameters.SampleHeightRatio = value; OnPropertyChanged(); } }

    [Browsable(false), STNodeProperty("测量通道", "兼容旧流程。无校正的彩色图固定取 G。", false, true)]
    public int Channel { get => parameters.Channel; set { } }

    [Browsable(false), STNodeProperty("输入解码指数", "兼容旧流程。解码指数固定为 1。", false, true)]
    public double DecodeExponent { get => parameters.DecodeExponent; set { } }

    protected override string GetCompactSummaryValue() =>
        $"{(HasPoiTemplate ? "POI (Re)" : $"{Rows}×{Columns}")}  {LowRatio * 100:G12}%–{HighRatio * 100:G12}%";

    protected override object CaptureExecutionParameters(CVStartCFC action) => new Settings(new()
    {
        Rows = Rows, Columns = Columns, MinimumContrast = MinimumContrast, SampleHeightRatio = SampleHeightRatio,
        LowRatio = LowRatio, HighRatio = HighRatio
    }, SearchRegion, SearchRegionPoiTemplate.Trim(), HasPoiTemplate ? PoiTemplateName.Trim() : string.Empty);

    protected override string BuildRunPayload(CVStartCFC action) =>
        JsonConvert.SerializeObject(new { ServiceName = NodeName, action.SerialNumber, Settings = GetExecutionParameters<Settings>(action) });

    private static TrailingWidthPoi[] ResolvePoints(string templateName, Int32Rect region)
    {
        var template = LocalPoiTemplateResolver.ResolvePoiTemplate(templateName, "拖尾 POI 模板");

        // ResolvePoiTemplate returns a per-run snapshot. Map centres before any non-uniform scaling.
        template.PoiPoints = new(template.PoiPoints.Where(point => !point.IsUnsetLuminousAreaCorner));
        foreach (var point in template.PoiPoints)
        {
            if (point.PointType == PoiShape.LeftTopRect)
            {
                point.PixX += point.PixWidth / 2;
                point.PixY += point.PixHeight / 2;
                point.PointType = PoiShape.Rect;
            }
            else if (point.PointType is not (PoiShape.Point or PoiShape.LegacySolidPoint or PoiShape.Circle or PoiShape.Rect))
                throw new InvalidOperationException($"拖尾 POI“{point.Name}”形状不受支持，请使用点、圆或矩形。");
        }
        // ImageView drawings have a canvas size, but need not have explicit reference corners.
        if (template.LeftTopX == null && template.LeftTopY == null && template.RightTopX == null && template.RightTopY == null
            && template.RightBottomX == null && template.RightBottomY == null && template.LeftBottomX == null && template.LeftBottomY == null)
        {
            if (template.Width <= 0 || template.Height <= 0)
                throw new InvalidOperationException($"拖尾 POI 模板“{templateName}”缺少画布尺寸，请设置参考四角或从原图重新保存模板。");
            template.LeftTopX = template.LeftBottomX = 0;
            template.LeftTopY = template.RightTopY = 0;
            template.RightTopX = template.RightBottomX = template.Width;
            template.LeftBottomY = template.RightBottomY = template.Height;
        }
        int right = region.X + region.Width, bottom = region.Y + region.Height;
        var points = LocalPoiRemappingCalculator.Remap(template,
            [new(region.X, region.Y), new(right, region.Y), new(right, bottom), new(region.X, bottom)]);
        return points.Select(point => new TrailingWidthPoi(point.X, point.Y, point.Name)).ToArray();
    }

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
            var region = settings.SearchRegion;
            if (settings.SearchRegionPoiTemplate.Length > 0)
            {
                var source = TemplatePoi.Params.FirstOrDefault(item => item.Key == settings.SearchRegionPoiTemplate)?.Value.Storage;
                region = LocalPoiSearchRegionResolver.Load(settings.SearchRegionPoiTemplate, source);
            }
            var roi = LocalFindLuminousAreaNode.ResolveRoi(region, lease.Metadata.Width, lease.Metadata.Height);
            if (settings.PoiTemplateName.Length > 0)
                settings.Parameters.PoiPoints = ResolvePoints(settings.PoiTemplateName, region);
            RectangleAlgorithmRoi? rectangle = roi.Width == 0 ? null : new(roi.X, roi.Y, roi.Width, roi.Height);
            var invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.TrailingWidth, settings.Parameters, rectangle);
            var timer = Stopwatch.StartNew();
            var token = action.RuntimeResources.StopToken;
            using var result = LocalFlowImageAlgorithmAdapter.ExecuteLuminanceOrRawAsync(lease, invocation, cancellationToken: token).AsTask().GetAwaiter().GetResult();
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
                    new
                    {
                        SourceMasterId = lease.MasterId, lease.FrameId, settings.Parameters, settings.SearchRegionPoiTemplate, SearchRegion = roi,
                        settings.PoiTemplateName, settings.Parameters.PoiPoints
                    },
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
