using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Algorithm.Local;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Services.POI;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.Engine.Templates.POI.BuildPoi;
using CVCommCore.CVAlgorithm;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using FlowEngineLib.Node.POI;
using FlowPoiPointTypes = FlowEngineLib.Node.POI.POIPointTypes;

namespace ColorVision.Engine.FlowProcessing.Nodes
{
    internal sealed class LocalRealPoiParameters
    {
        public required PoiParam Poi { get; init; }
        public int SourceMasterId { get; init; } = -1;
        public bool MemoryOnly { get; init; }
        internal KeyboardLayout? Keyboard { get; init; }

        internal ViewResultAlgType ResultType(int channels) => Keyboard == null
            ? LocalPoiCalculator.ResolveResultType(channels)
            : channels == 1 ? ViewResultAlgType.POI_Y_V2 : ViewResultAlgType.POI_XYZ_V2;
    }

    internal static class LocalRealPoiInputResolver
    {
        internal static (LocalRealPoiParameters? Layout, LocalFlowPoiPointSet? PointSet) ResolveInput(CVStartCFC action,
            CVStartCFC pointInput, int inputMasterId, int inputResultType, string imageInputName, MySqlConnectedEndpoint? endpoint,
            LocalFlowFrame? image = null)
        {
            if (image != null && KeyboardLayout.ForFrame(action, image.FrameId.ToString("N")) is { } keyboard)
            {
                if (inputResultType != (int)ViewResultAlgType.KB_Raw || !pointInput.TryGetCurrentFrame(out var raw)
                    || raw == null || raw.MasterId != inputMasterId
                    || !ReferenceEquals(keyboard, KeyboardLayout.ForFrame(action, raw.FrameId.ToString("N"))))
                    throw new InvalidOperationException("键盘校正图和 IN_POI 必须来自同一次 KB 计算。");
                return (new LocalRealPoiParameters
                {
                    Poi = new PoiParam { Id = inputMasterId, Name = keyboard.TemplateName },
                    SourceMasterId = inputMasterId, MemoryOnly = !action.PersistResults, Keyboard = keyboard
                }, null);
            }
            pointInput.Data.TryGetValue("MasterValue", out object? handle);
            if (LocalFlowPoiPointSet.TryResolve(action, handle?.ToString(), out LocalFlowPoiPointSet? points))
                return (null, points);
            if (LocalPoiRemappingCalculator.ReadRuntimeLayout(action, handle?.ToString()) is { } layout)
                return (new LocalRealPoiParameters { Poi = layout, SourceMasterId = 0, MemoryOnly = true }, null);
            return (Resolve(inputMasterId, inputResultType, imageInputName, endpoint), null);
        }

        internal static LocalRealPoiParameters FromPointSet(LocalFlowPoiPointSet pointSet, LocalFlowFrame frame)
            => new() { Poi = pointSet.CreateTemplate(frame), SourceMasterId = 0, MemoryOnly = true };

        public static LocalRealPoiParameters Resolve(int inputMasterId, int inputResultType, string imageInputName)
            => Resolve(inputMasterId, inputResultType, imageInputName, MySqlControl.GetInstance().ConnectedEndpoint);

        internal static LocalRealPoiParameters Resolve(int inputMasterId, int inputResultType, string imageInputName, MySqlConnectedEndpoint? endpoint)
        {
            if (inputMasterId <= 0)
            {
                throw new InvalidOperationException("IN_POI 没有有效的布点结果，请连接上游关注点布点节点。");
            }
            if (inputResultType is (int)CVCommCore.CVResultType.Camera_Img
                or (int)CVCommCore.CVResultType.Algorithm_Calibration)
            {
                throw new InvalidOperationException($"IN_POI 接收到的是图像结果：MasterId={inputMasterId}，ResultType={inputResultType}。当前两条输入线可能接反；图像应连接 {imageInputName}，关注点布点应连接 IN_POI。");
            }
            return new LocalRealPoiParameters
            {
                Poi = BuildPoiFromInput(inputMasterId, inputResultType, endpoint
                    ?? throw new InvalidOperationException("读取 IN_POI 数据库布点结果需要连接 MySQL。")),
                SourceMasterId = inputMasterId
            };
        }

        private static PoiParam BuildPoiFromInput(int masterId, int masterResultType, MySqlConnectedEndpoint endpoint)
        {
            using var db = endpoint.CreateDbClient();
            List<PoiPointResultModel> details = FlowNodeTiming.Run("ReadPoiLayoutDetails", () =>
                db.Queryable<PoiPointResultModel>().Where(row => row.Pid == masterId).ToList());
            PoiParam poi = new() { Id = masterId, Name = $"IN_POI#{masterId}" };
            foreach (PoiPointResultModel detail in details)
            {
                poi.PoiPoints.Add(new PoiPoint
                {
                    Id = detail.PoiId ?? detail.Id,
                    Name = string.IsNullOrWhiteSpace(detail.PoiName) ? (detail.PoiId ?? detail.Id).ToString() : detail.PoiName,
                    PointType = detail.PoiType.ToPoiShape(),
                    PixX = detail.PoiX ?? 0,
                    PixY = detail.PoiY ?? 0,
                    PixWidth = Math.Max(detail.PoiWidth ?? 1, 1),
                    PixHeight = Math.Max(detail.PoiHeight ?? 1, 1)
                });
            }
            if (poi.PoiPoints.Count > 0) return poi;

            List<PoiCieFileModel> files = FlowNodeTiming.Run("FindPoiLayoutFiles", () =>
                db.Queryable<PoiCieFileModel>().Where(row => row.Pid == masterId).ToList());
            foreach (PoiCieFileModel file in files)
            {
                if (string.IsNullOrWhiteSpace(file.FileUrl) || !File.Exists(file.FileUrl)) continue;
                POIPointInfo? pointInfo = FlowNodeTiming.Run("ReadPoiLayoutFile", () => ViewHandleBuildPoiFile.ReadPOIPointFromCSV(file.FileUrl));
                if (pointInfo?.Positions == null || pointInfo.HeaderInfo == null) continue;
                int pointId = poi.PoiPoints.Count + 1;
                foreach (POIPointPosition position in pointInfo.Positions)
                {
                    poi.PoiPoints.Add(new PoiPoint
                    {
                        Id = pointId,
                        Name = pointId.ToString(),
                        PointType = pointInfo.HeaderInfo.PointType.ToPoiShape(),
                        PixX = position.PixelX,
                        PixY = position.PixelY,
                        PixWidth = Math.Max(pointInfo.HeaderInfo.Width, 1),
                        PixHeight = Math.Max(pointInfo.HeaderInfo.Height, 1)
                    });
                    pointId++;
                }
                poi.PoiConfig.AreaRectRow = pointInfo.HeaderInfo.Rows;
                poi.PoiConfig.AreaRectCol = pointInfo.HeaderInfo.Cols;
            }
            if (poi.PoiPoints.Count == 0)
            {
                throw new InvalidOperationException($"IN_POI 无法加载布点数据：MasterId={masterId}，ResultType={masterResultType}；数据库明细和布点文件均为空。");
            }
            return poi;
        }
    }

    internal sealed class LocalRealPoiNodeResultData
    {
        public string FrameId { get; init; } = string.Empty;
        public int MasterId { get; init; }
        public int MasterResultType { get; init; } = (int)ViewResultAlgType.POI_XYZ;
        public int CieMasterId { get; init; }
        public int PoiSourceMasterId { get; init; }
        public string PoiTemplateName { get; init; } = string.Empty;
        public int PointCount { get; init; }
        public int TotalTime { get; init; }
        public object? POIResult { get; init; }
        public bool MemoryOnly { get; init; }
        public string? ResultHandle { get; init; }
        public bool DatabasePersisted { get; init; } = true;
        public string? ResultCsvFile { get; init; }
    }

    [STNode("Flow_LocalDevices", "实时 POI", CategoryOrder = 9900, NodeOrder = 60)]
    public sealed class LocalRealPoiNode : LocalFlowNodeBase
    {
        private static readonly string[] InputPortNames = { "IN_CIE", "IN_POI" };
        internal string? DeviceCodeOverride { get; init; }
        internal POITypeData? PointTypeOverride { get; init; }

        private string resultDirectory = string.Empty;
        [Category("本地 POI"), STNodeProperty("本地结果目录", "内存点集测量时可选的 CSV 输出目录（绝对路径）；留空不写文件，不写数据库。", true)]
        public string ResultDirectory { get => resultDirectory; set { resultDirectory = value ?? string.Empty; OnPropertyChanged(); } }

        public LocalRealPoiNode() : base("实时 POI", "LocalRealPOI", "Real_POI", InputPortNames)
        {
        }

        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
        {
            MySqlConnectedEndpoint? endpoint = LocalFlowResultPersistence.ResolveEndpoint(action);
            bool loadedFromFile = !TryGetCurrentInputImageFrame(action, out int imageMasterId, out _, out LocalFlowFrame? currentFrame);
            if (loadedFromFile)
            {
                string path = ResolveInputImageFilePath(action, 0, endpoint);
                if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("图像输入端没有 CIE、带校正参数的 RAW 或图像结果文件。");
                currentFrame = FlowNodeTiming.Run("OpenImage", () => LocalFrameFileService.Load(path));
                currentFrame.MasterId = imageMasterId;
            }
            try
            {
                string? imagePath = string.IsNullOrWhiteSpace(currentFrame!.CvCieFilePath) ? currentFrame.CvRawFilePath : currentFrame.CvCieFilePath;
                _ = TryGetInputMasterResult(action, 1, out int poiInputMasterId, out int poiInputResultType, out _);
                CVStartCFC pointInput = GetInputActionSnapshot(action, 1) ?? action;
                var (layout, pointSet) = LocalRealPoiInputResolver.ResolveInput(action, pointInput, poiInputMasterId, poiInputResultType,
                    InputPortNames[0], endpoint, currentFrame);
                LocalRealPoiParameters parameters = layout ?? LocalRealPoiInputResolver.FromPointSet(pointSet!, currentFrame);
                PoiParam poi = parameters.Keyboard == null && PointTypeOverride.HasValue ? ApplyPointType(parameters.Poi, PointTypeOverride.Value) : parameters.Poi;

                Stopwatch stopwatch = Stopwatch.StartNew();
                LocalPoiResultSet result;
                using (LocalFlowFrameLease frame = currentFrame.Acquire())
                {
                    result = parameters.Keyboard?.Measure(frame) ?? LocalPoiCalculator.Calculate(frame, poi, endpoint);
                }
                stopwatch.Stop();
                int totalTime = checked((int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue));
                action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
                ViewResultAlgType resultType = parameters.ResultType(currentFrame.Metadata.Channels);
                if (parameters.MemoryOnly || !action.PersistResults)
                {
                    (string handle, string? csvFile) = LocalPoiCalculator.StoreRuntimeResult(action, result, resultType, ResultDirectory);
                    action.SetCurrentFrame(currentFrame);
                    loadedFromFile = false;
                    return new LocalNodeExecutionResult { Data = new LocalRealPoiNodeResultData
                    {
                        FrameId = result.FrameId, MasterId = 0, MasterResultType = (int)resultType,
                        CieMasterId = currentFrame.MasterId, PoiSourceMasterId = 0, PoiTemplateName = result.TemplateName,
                        PointCount = result.Points.Count, TotalTime = totalTime, MemoryOnly = csvFile == null, DatabasePersisted = false, ResultHandle = handle, ResultCsvFile = csvFile
                    } };
                }
                int masterId = LocalFlowResultPersistence.SaveAlgorithmResultWithDetails(
                    action,
                    resultType,
                    poi.Id,
                    poi.Name,
                    imagePath,
                    DeviceCodeOverride,
                    ZIndex,
                    totalTime,
                    new
                    {
                        CieMasterId = currentFrame.MasterId,
                        POISourceMasterId = parameters.SourceMasterId > 0 ? (int?)parameters.SourceMasterId : null,
                        CalibrationTemplate = currentFrame.Metadata.CalibrationTemplate,
                        POITemplate = poi.Name,
                        FlipMode = currentFrame.Metadata.FlipMode.ToString(),
                        FlipApplied = currentFrame.IsFlipApplied,
                        ImageRead = loadedFromFile,
                        InputBuffer = currentFrame.HasCie ? "CIE" : "RAW",
                        MemoryOnly = string.IsNullOrWhiteSpace(imagePath)
                    },
                    id => LocalPoiCalculator.CreateDetails(id, result),
                    endpoint: endpoint ?? throw new InvalidOperationException("保存实时 POI 需要连接 MySQL。"));

                action.SetRuntimeResource(LocalFlowFrameRuntime.GetPoiResultResourceKey(currentFrame.FrameId), result);
                action.SetRuntimeResource(LocalPoiCalculator.ResultResourceKey(masterId), result);
                action.Data["LocalPoiCount"] = result.Points.Count;
                action.Data["LocalPoiSourceMasterId"] = parameters.SourceMasterId;
                action.MasterValue(null, masterId, (int)resultType);
                action.SetCurrentFrame(currentFrame);
                loadedFromFile = false;
                ResultMessageBus.Default.PublishPersisted(DeviceCodeOverride == null ? ResultRoutes.LocalFlow : ResultRoutes.Algorithm,
                    ResultKinds.Algorithm, DeviceCodeOverride ?? string.Empty, OperatorCode, action.SerialNumber, ExecutionNodeId, ZIndex,
                    masterId, (int)resultType, databaseEndpoint: endpoint);
                return new LocalNodeExecutionResult
                {
                    Data = new LocalRealPoiNodeResultData
                    {
                        FrameId = currentFrame.FrameId.ToString("N"),
                        MasterId = masterId,
                        MasterResultType = (int)resultType,
                        CieMasterId = currentFrame.MasterId,
                        PoiSourceMasterId = parameters.SourceMasterId,
                        PoiTemplateName = result.TemplateName,
                        PointCount = result.Points.Count,
                        TotalTime = totalTime,
                        POIResult = result.Points
                    }
                };
            }
            finally
            {
                if (loadedFromFile) currentFrame?.Dispose();
            }
        }

        internal static PoiParam ApplyPointType(PoiParam source, POITypeData definition)
        {
            if (definition.PointType is FlowPoiPointTypes.None or FlowPoiPointTypes.SubPixel or FlowPoiPointTypes.SolidPoint_KB) return source;
            PoiShape shape = definition.PointType switch
            {
                FlowPoiPointTypes.SolidPoint => PoiShape.Point,
                FlowPoiPointTypes.Circle => PoiShape.Circle,
                FlowPoiPointTypes.Rect => PoiShape.Rect,
                _ => throw new NotSupportedException($"本地实时关注点不支持类型：{definition.PointType}")
            };
            if (shape != PoiShape.Point && (!float.IsFinite(definition.Width) || !float.IsFinite(definition.Height)
                || definition.Width <= 0 || definition.Height <= 0)) throw new InvalidOperationException("POI 宽度和高度必须是有限正数。");
            PoiParam output = new() { Id = source.Id, Name = source.Name };
            foreach (PoiPoint point in source.PoiPoints)
                output.PoiPoints.Add(new PoiPoint { Id = point.Id, Name = point.Name, PointType = shape, PixX = point.PixX, PixY = point.PixY,
                    PixWidth = shape == PoiShape.Point ? 1 : definition.Width, PixHeight = shape == PoiShape.Point ? 1 : definition.Height });
            return output;
        }

        protected override string BuildRunPayload(CVStartCFC action)
        {
            return JsonConvert.SerializeObject(new
            {
                ServiceName = NodeName,
                EventName = OperatorCode,
                action.SerialNumber,
                InputMode = "CurrentFrameThenInputFile",
                InputPorts = InputPortNames
            });
        }
    }
}
