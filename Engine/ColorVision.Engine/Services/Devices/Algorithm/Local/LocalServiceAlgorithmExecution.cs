using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Algorithm.LocalMtf;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.Node.OLED;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Algorithm.Local;

internal sealed class LocalServiceAlgorithmExecution : FlowLocalExecution
{
    private readonly CVMQTTRequest request;
    private readonly Algorithm2InParam data;
    private readonly CVStartCFC imageInput, roiInput;
    private readonly LocalFlowFrame frame;
    private readonly MySqlConnectedEndpoint? endpoint;
    private readonly ServiceAlgorithmTemplate template;
    private readonly IServiceAlgorithmLibrary library;
    private readonly FlowNodeTiming timing = new();
    private LocalFlowFrameLease? lease;
    private string? result;
    private ServiceAlgorithmException? sdkFailure;
    private int elapsed;

    public override string? FailureMessage => sdkFailure?.Message;

    internal static void Register() => RegisterBackend(nameof(LocalServiceAlgorithmExecution),
        node => node is Algorithm2InNode algorithm && CanRunLocally(algorithm),
        (node, request) => node is Algorithm2InNode algorithm ? TryCreate(algorithm, request, ServiceAlgorithmLibrary.TryOpen) : null);

    private static bool CanRunLocally(Algorithm2InNode node)
    {
        if (node.Algorithm is not (Algorithm2Type.MTF or Algorithm2Type.十字计算)) return false;
        return HasLocalImageSource(node)
            && ServiceAlgorithmTemplate.Match(node.Algorithm, node.BuildTemp(), null) != null
            && ServiceAlgorithmLibrary.TryOpen() != null;
    }

    internal static bool HasLocalImageSource(CVBaseServerNode node)
    {
        // Follow IN_IMG only. A saved multi-row timer forwards each input to its own output.
        var input = node.GetAllInputOptions().FirstOrDefault();
        HashSet<STNodeOption> visited = [];
        while (input is { ConnectionCount: 1 } && visited.Add(input))
        {
            var output = input.ConnectedOption.First();
            var source = output.Owner;
            if (source is not ISTNodeHub)
                return source is LocalCameraNode or TestMessageBoxNode or CVBaseServerNode { NodeType: "Camera", RequiresRemoteService: false };

            int index = Array.IndexOf(source.GetAllOutputOptions(), output);
            var inputs = source.GetAllInputOptions();
            if ((uint)index >= (uint)inputs.Length) return false;
            input = inputs[index];
        }
        return false;
    }

    internal static LocalServiceAlgorithmExecution? TryCreate(Algorithm2InNode node, CVMQTTRequest request,
        Func<IServiceAlgorithmLibrary?> openLibrary)
    {
        if (node.Algorithm is not (Algorithm2Type.MTF or Algorithm2Type.十字计算) || request.Data is not Algorithm2InParam data)
            return null;
        // A hub can be triggered by either arrival. Only IN_IMG owns the source frame.
        var (image, roi) = node.GetExecutionInputs();
        if (image == null || roi == null || !image.IsSameExecutionIteration(roi)
            || !image.TryGetCurrentFrame(out var frame) || frame == null || !frame.HasRaw || !frame.IsRawFlipApplied
            || frame.Metadata.PrimaryBufferKind != LocalFrameBufferKind.CvRaw || frame.Metadata.SourceBpp is not (8 or 16)
            || frame.Metadata.Channels is not (1 or 3) || data.MasterResultType != (int)CVCommCore.CVResultType.Camera_Img
            || (data.MasterId > 0 && data.MasterId != frame.MasterId)) return null;

        MySqlConnectedEndpoint? endpoint = image.PersistResults || data.POI_MasterId > 0 ? LocalFlowResultPersistence.ResolveEndpoint(image) : null;
        if (image.PersistResults && endpoint == null) return null;
        var template = ServiceAlgorithmTemplate.Match(node.Algorithm, data.TemplateParam, endpoint);
        if (template == null || request.EventName != template.Type.ToString() || openLibrary() is not { } library) return null;
        return new(request, data, image, roi, frame, template, library, endpoint);
    }

    private LocalServiceAlgorithmExecution(CVMQTTRequest request, Algorithm2InParam data, CVStartCFC imageInput, CVStartCFC roiInput,
        LocalFlowFrame frame, ServiceAlgorithmTemplate template, IServiceAlgorithmLibrary library, MySqlConnectedEndpoint? endpoint)
    {
        this.request = request;
        this.data = data;
        this.imageInput = imageInput;
        this.roiInput = roiInput;
        this.frame = frame;
        this.template = template;
        this.library = library;
        this.endpoint = endpoint;
    }

    public override void Bind(CVStartCFC action)
    {
        if (!action.IsSameExecutionIteration(imageInput) || request.SerialNumber != action.SerialNumber)
            throw new InvalidOperationException("图像与本次算法请求的批次或轮次不匹配。");
        lease = frame.Acquire();
    }

    public override void Execute()
    {
        using var activation = timing.Activate();
        LocalFlowFrameLease image = lease ?? throw new InvalidOperationException("算法请求尚未绑定图像帧。");
        CancellationToken stop = imageInput.RuntimeResources.StopToken;
        stop.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        string roi = FlowNodeTiming.Run("ResolveRoi", ResolveRoi);
        try
        {
            string json = FlowNodeTiming.Run("Calculate" + request.EventName, () => library.Run(template.Type, image, template.Json, roi, stop));
            if (JObject.Parse(json)["result"] is not JArray) throw new InvalidDataException($"{request.EventName} SDK 返回的结果格式无效。");
            result = json;
        }
        catch (ServiceAlgorithmException failure) { sdkFailure = failure; }
        stop.ThrowIfCancellationRequested();
        elapsed = checked((int)timer.ElapsedMilliseconds);
    }

    private string ResolveRoi()
    {
        if (data.POI_MasterId <= 0 && (!roiInput.Data.TryGetValue("MasterValue", out var value) || string.IsNullOrEmpty(value?.ToString())))
            return string.Empty;
        int resultType = -1;
        roiInput.GetDataValueInt("MasterResultType", ref resultType);
        var (layout, points) = LocalRealPoiInputResolver.ResolveInput(imageInput, roiInput, data.POI_MasterId, resultType, "IN_IMG", endpoint);
        var poi = layout?.Poi ?? points?.CreateTemplate(frame) ?? throw new InvalidOperationException("IN_ROI 没有有效的布点结果。");
        return BuildRoiJson(poi);
    }

    internal static string BuildRoiJson(PoiParam poi) => JsonConvert.SerializeObject(new
    {
        RoiRects = poi.PoiPoints.Select(LocalMtfRoiAdapter.ToServiceRegion).Select(r => new { r.x, r.y, r.w, r.h, r.name })
    });

    public override object Complete(CVStartCFC action)
    {
        using var activation = timing.Activate();
        if (action.ShouldStop || !action.IsSameExecutionIteration(imageInput)) throw new OperationCanceledException("流程已停止或轮次已变化。");
        if (result == null && sdkFailure == null) throw new InvalidOperationException("未获得算法结果。");
        string? imagePath = frame.ResolveResultImageFilePath();
        int masterId = 0;
        string? file = null;
        if (action.PersistResults)
        {
            var database = endpoint ?? throw new InvalidOperationException("保存算法结果需要连接数据库。");
            var master = new AlgResultMasterModel
            {
                BatchId = LocalFlowResultPersistence.ResolveBatchId(action, database), DeviceCode = request.DeviceCode,
                TId = data.TemplateParam.ID, TName = template.Name, ImgFile = imagePath, ImgFileType = template.Type,
                version = template.Version, Zindex = request.ZIndex, Params = template.Json, TotalTime = elapsed,
                SMUDataID = data.SMUData?.MasterId > 0 ? data.SMUData.MasterId : null,
                ResultCode = sdkFailure == null ? 0 : -1, Result = FailureMessage ?? "ok", CreateDate = DateTime.Now
            };
            if (sdkFailure != null)
            {
                action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
                masterId = FlowNodeTiming.Run("SaveFailure", () => AlgResultMasterDao.InsertResult(database, master));
                if (masterId <= 0) throw new InvalidOperationException($"保存 {template.Type} 失败记录时未返回有效 ID。");
            }
            else
            {
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ColorVision", "Results", request.EventName);
                (masterId, file) = FlowNodeTiming.Run("SaveResult", () => LocalAlgorithmJsonFile.Save(master, result!, directory,
                    () => new SqlSugarLocalFlowResultTransaction<DetailCommonModel>(database), action.RuntimeResources.StopToken));
            }
            FlowNodeTiming.Run("PublishResult", () => ResultMessageBus.Default.PublishPersisted(ResultRoutes.LocalFlow,
                ResultKinds.Algorithm, request.DeviceCode, request.EventName, action.SerialNumber, request.DeviceNodeCode,
                request.ZIndex, masterId, (int)template.Type, database));
        }
        action.Data[LocalFlowFrameRuntime.FrameIdDataKey] = frame.FrameId.ToString("N");
        string? masterValue = action.PersistResults ? null : result;
        action.MasterValue(masterValue, masterId, (int)template.Type);
        return new
        {
            MasterId = masterId, MasterValue = masterValue, MasterResultType = (int)template.Type, ResultType = (int)template.Type, MasterResultCode = sdkFailure?.Code,
            TemplateName = template.Name, ImgFileName = imagePath, ResultFileName = file, TotalTime = elapsed,
            Backend = "Local", LibraryVersion = library.Version, SourceMasterId = data.MasterId, PoiMasterId = data.POI_MasterId,
            ImageRead = false, DatabasePersisted = action.PersistResults, Timing = timing.Finish()
        };
    }

    public override void Dispose() => Interlocked.Exchange(ref lease, null)?.Dispose();
}
