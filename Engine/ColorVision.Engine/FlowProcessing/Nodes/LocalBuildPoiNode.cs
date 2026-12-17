using ColorVision.Engine.PropertyEditor;
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Services.Results.LightArea;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.BuildPoi;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.Nodes
{
    internal sealed class LocalBuildPoiNodeResultData
    {
        public int MasterId { get; init; }
        public int MasterResultType { get; init; } = (int)ViewResultAlgType.BuildPOI;
        public int SourceMasterId { get; init; }
        public int SourceResultType { get; init; }
        public string TemplateName { get; init; } = string.Empty;
        public string? LayoutTemplateName { get; init; }
        public int PointCount { get; init; }
        public int TotalTime { get; init; }
        public bool DatabasePersisted { get; init; }
        public string? ResultHandle { get; init; }
        // A compatibility node passes the reply through CVTransAction.NodeFinished again.
        [JsonIgnore] public string? MasterValue => ResultHandle;
    }

    [STNode("Flow_LocalDevices", "关注点布点(Re)", CategoryOrder = 9900, NodeOrder = 40)]
    public sealed class LocalBuildPoiNode : LocalFlowNodeBase
    {
        private string layoutRoiTemplateName = "POI_W_AUTO";
        private string rePoiTemplateName = "POI_Black";
        internal string? PointNamePrefix { get; init; }

        [Category("本地关注点布点(Re)")]
        [STNodeProperty("布点 ROI", "包含目标四角点的 POI 模板，例如 POI_W_AUTO", true)]
        [PropertyEditorType(typeof(PoiTemplatePropertiesEditor))]
        public string LayoutROITemplateName
        {
            get => layoutRoiTemplateName;
            set
            {
                layoutRoiTemplateName = value ?? string.Empty;
                OnPropertyChanged();
            }
        }

        [Category("本地关注点布点(Re)")]
        [STNodeProperty("POI 模板(Re)", "包含画布四角参考点、用于 ReMapping 的 POI 模板", true)]
        [PropertyEditorType(typeof(PoiTemplatePropertiesEditor))]
        public string RePOITemplateName
        {
            get => rePoiTemplateName;
            set
            {
                rePoiTemplateName = value ?? string.Empty;
                OnPropertyChanged();
            }
        }

        public LocalBuildPoiNode() : base("关注点布点(Re)", "LocalBuildPOI", "BuildPOI")
        {
        }

        protected override string GetCompactSummaryValue() => CompactValueOrDash(RePOITemplateName);

        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
        {
            MySqlConnectedEndpoint? endpoint = LocalFlowResultPersistence.ResolveEndpoint(action);
            _ = TryGetInputMasterResult(action, 0, out int sourceMasterId, out int sourceResultType, out _);
            PoiParam template = FlowNodeTiming.Run("LoadPoiTemplate", () => LocalPoiTemplateResolver.ResolvePoiTemplate(RePOITemplateName, "POI 模板(Re)"));
            string? layoutTemplateName = null;
            LocalPoiMappingPoint[] layout = FlowNodeTiming.Run("ResolvePoiLayout", () => ResolveLayout(sourceMasterId, sourceResultType, endpoint, out layoutTemplateName));

            List<LocalPoiRemappedPoint> points;
            Stopwatch stopwatch;
            using (FlowNodeTiming.Stage? remapStage = FlowNodeTiming.Measure("RemapPoi"))
            {
                stopwatch = Stopwatch.StartNew();
                points = LocalPoiRemappingCalculator.Remap(template, layout, PointNamePrefix);
                stopwatch.Stop();
                remapStage?.Complete();
            }
            int totalTime = checked((int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue));
            action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
            int masterId = action.PersistResults ? FlowNodeTiming.Run("PersistPoiLayout", () => LocalFlowResultPersistence.SaveAlgorithmResultWithDetails(
                action,
                ViewResultAlgType.BuildPOI,
                template.Id,
                template.Name,
                null,
                null,
                ZIndex,
                totalTime,
                new
                {
                    BuildType = "ReMapping",
                    SourceMasterId = sourceMasterId,
                    SourceResultType = sourceResultType,
                    LayoutROITemplate = layoutTemplateName,
                    RePOITemplate = template.Name,
                    PointCount = points.Count,
                    ImageRead = false,
                    MemoryOnly = true
                }, id => LocalPoiRemappingCalculator.CreateDetails(id, points),
                endpoint: endpoint ?? throw new InvalidOperationException("保存关注点布点结果需要连接 MySQL。"))) : 0;
            string? handle = action.PersistResults ? null : LocalPoiRemappingCalculator.StoreRuntimeLayout(action, template.Name, points);
            action.Data["LocalBuildPoiCount"] = points.Count;
            action.Data["LocalBuildPoiSourceMasterId"] = sourceMasterId;
            action.MasterValue(handle, masterId, (int)ViewResultAlgType.BuildPOI);
            if (action.PersistResults)
                ResultMessageBus.Default.PublishPersisted(ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty, OperatorCode,
                    action.SerialNumber, ExecutionNodeId, ZIndex, masterId, (int)ViewResultAlgType.BuildPOI, databaseEndpoint: endpoint);
            return new LocalNodeExecutionResult
            {
                Data = new LocalBuildPoiNodeResultData
                {
                    MasterId = masterId,
                    SourceMasterId = sourceMasterId,
                    SourceResultType = sourceResultType,
                    TemplateName = template.Name,
                    LayoutTemplateName = layoutTemplateName,
                    PointCount = points.Count,
                    TotalTime = totalTime,
                    DatabasePersisted = action.PersistResults,
                    ResultHandle = handle
                }
            };
        }

        protected override string BuildRunPayload(CVStartCFC action)
        {
            return JsonConvert.SerializeObject(new
            {
                ServiceName = NodeName,
                EventName = OperatorCode,
                action.SerialNumber,
                BuildType = "ReMapping",
                LayoutROITemplateName,
                RePOITemplateName,
                ImageRead = false
            });
        }

        private LocalPoiMappingPoint[] ResolveLayout(int sourceMasterId, int sourceResultType, MySqlConnectedEndpoint? endpoint, out string? layoutTemplateName)
        {
            if (!string.IsNullOrWhiteSpace(LayoutROITemplateName))
            {
                PoiParam layoutTemplate = LocalPoiTemplateResolver.ResolvePoiTemplate(LayoutROITemplateName, "布点 ROI");
                if (layoutTemplate.PoiPoints.Count != 4)
                {
                    throw new InvalidOperationException($"布点 ROI 必须包含 4 个角点：{layoutTemplate.Name}，当前为 {layoutTemplate.PoiPoints.Count} 个。");
                }
                layoutTemplateName = layoutTemplate.Name;
                return layoutTemplate.PoiPoints
                    .Select(point => new LocalPoiMappingPoint(point.PixX, point.PixY))
                    .ToArray();
            }

            layoutTemplateName = null;
            if (sourceMasterId <= 0)
            {
                throw new InvalidOperationException("请选择布点 ROI，或连接有效的光区四角结果。");
            }
            if (!IsSupportedSourceResult(sourceResultType))
            {
                throw new InvalidOperationException($"IN 接收到的不是光区四角结果：MasterId={sourceMasterId}，ResultType={sourceResultType}；相机输入请配置布点 ROI。");
            }
            using var db = (endpoint ?? throw new InvalidOperationException("读取历史光区四角结果需要连接 MySQL。")).CreateDbClient();
            List<AlgResultLightAreaModel> sourcePoints = db.Queryable<AlgResultLightAreaModel>()
                .Where(point => point.Pid == sourceMasterId).OrderBy(point => point.Id).ToList();
            if (sourcePoints.Count != 4)
            {
                throw new InvalidOperationException($"光区结果必须包含 4 个角点：MasterId={sourceMasterId}，当前为 {sourcePoints.Count} 个。");
            }
            return sourcePoints
                .Select(point => new LocalPoiMappingPoint(point.PosX, point.PosY))
                .ToArray();
        }

        private static bool IsSupportedSourceResult(int resultType)
        {
            return resultType is (int)ViewResultAlgType.FindLightArea
                or (int)ViewResultAlgType.BlackMura_Calc;
        }
    }

    [STNode("Flow_LocalDevices", "关注点布点(参数)", CategoryOrder = 9900, NodeOrder = 45)]
    [Obsolete("Parameter-based local POI layout is retained only for loading existing flows. Use the legacy POI layout node when needed.")]
    public sealed class LocalBuildPoiByTemplateNode : LocalFlowNodeBase
    {
        private string parameterTemplateName = string.Empty;
        private string layoutRoiTemplateName = "POI_W_AUTO";

        [Category("本地关注点布点(参数)")]
        [STNodeProperty("参数模板", "使用行列、边距、点类型和点尺寸生成关注点", true)]
        [PropertyEditorType(typeof(BuildPoiTemplatePropertiesEditor))]
        public string ParameterTemplateName
        {
            get => parameterTemplateName;
            set
            {
                parameterTemplateName = value ?? string.Empty;
                OnPropertyChanged();
            }
        }

        [Category("本地关注点布点(参数)")]
        [STNodeProperty("布点 ROI", "提供布点区域的 POI 模板，例如 POI_W_AUTO", true)]
        [PropertyEditorType(typeof(PoiTemplatePropertiesEditor))]
        public string LayoutROITemplateName
        {
            get => layoutRoiTemplateName;
            set
            {
                layoutRoiTemplateName = value ?? string.Empty;
                OnPropertyChanged();
            }
        }

        public LocalBuildPoiByTemplateNode() : base("关注点布点(参数)", "LocalBuildPOICommon", "BuildPOI")
        {
        }

        protected override string GetCompactSummaryValue() => CompactValueOrDash(ParameterTemplateName);

        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
        {
            MySqlConnectedEndpoint? endpoint = LocalFlowResultPersistence.ResolveEndpoint(action);
            ParamBuildPoi parameter = LocalPoiTemplateResolver.ResolveBuildPoiTemplate(ParameterTemplateName);
            PoiParam layoutTemplate = LocalPoiTemplateResolver.ResolvePoiTemplate(LayoutROITemplateName, "布点 ROI");

            Stopwatch stopwatch = Stopwatch.StartNew();
            List<LocalPoiRemappedPoint> points = LocalPoiLayoutCalculator.Build(parameter, layoutTemplate);
            stopwatch.Stop();
            int totalTime = checked((int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue));
            action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
            int masterId = action.PersistResults ? LocalFlowResultPersistence.SaveAlgorithmResultWithDetails(
                action,
                ViewResultAlgType.BuildPOI,
                parameter.Id,
                parameter.Name,
                null,
                null,
                ZIndex,
                totalTime,
                new
                {
                    BuildType = "Common",
                    ParameterTemplate = parameter.Name,
                    LayoutROITemplate = layoutTemplate.Name,
                    parameter.POILayout,
                    PointCount = points.Count,
                    ImageRead = false,
                    MemoryOnly = true
                }, id => LocalPoiRemappingCalculator.CreateDetails(id, points),
                endpoint: endpoint ?? throw new InvalidOperationException("保存关注点布点结果需要连接 MySQL。")) : 0;
            string? handle = action.PersistResults ? null : LocalPoiRemappingCalculator.StoreRuntimeLayout(action, parameter.Name, points);
            action.Data["LocalBuildPoiCount"] = points.Count;
            action.MasterValue(handle, masterId, (int)ViewResultAlgType.BuildPOI);
            if (action.PersistResults)
                ResultMessageBus.Default.PublishPersisted(ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty, OperatorCode,
                    action.SerialNumber, NodeID, ZIndex, masterId, (int)ViewResultAlgType.BuildPOI, databaseEndpoint: endpoint);
            return new LocalNodeExecutionResult
            {
                Data = new LocalBuildPoiNodeResultData
                {
                    MasterId = masterId,
                    TemplateName = parameter.Name,
                    LayoutTemplateName = layoutTemplate.Name,
                    PointCount = points.Count,
                    TotalTime = totalTime,
                    DatabasePersisted = action.PersistResults,
                    ResultHandle = handle
                }
            };
        }

        protected override string BuildRunPayload(CVStartCFC action)
        {
            return JsonConvert.SerializeObject(new
            {
                ServiceName = NodeName,
                EventName = OperatorCode,
                action.SerialNumber,
                BuildType = "Common",
                ParameterTemplateName,
                LayoutROITemplateName,
                ImageRead = false
            });
        }
    }
}
