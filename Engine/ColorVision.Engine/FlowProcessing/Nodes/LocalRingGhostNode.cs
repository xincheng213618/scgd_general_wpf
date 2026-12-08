using ColorVision.Algorithms;
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.RingGhost;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.Nodes;

internal sealed record LocalRingGhostSaveRequest(CVStartCFC Action, LocalRingGhostResult Measurement,
    string? ImageFile, string Directory, int ZIndex, int TotalTime, object Parameters, MySqlConnectedEndpoint? DatabaseEndpoint);
internal sealed record LocalRingGhostSavedResult(int MasterId, string ResultFilePath);
internal interface ILocalRingGhostNodeServices
{
    LocalFlowFrame LoadFrame(string path);
    MeasureResultImgModel? GetImageResult(int id, MySqlConnectedEndpoint? endpoint);
    AlgorithmResult Detect(LocalFlowFrameLease frame, AlgorithmInvocation invocation);
    LocalRingGhostSavedResult Save(LocalRingGhostSaveRequest request);
    void Publish(string serialNumber, string nodeId, int zIndex, int masterId, MySqlConnectedEndpoint? endpoint);
}

internal sealed class LocalRingGhostNodeServices : ILocalRingGhostNodeServices
{
    public LocalFlowFrame LoadFrame(string path) => LocalFrameFileService.Load(path);
    public MeasureResultImgModel? GetImageResult(int id, MySqlConnectedEndpoint? endpoint) =>
        MeasureImgResultDao.ReadResult(RequireEndpoint(endpoint), id);
    public AlgorithmResult Detect(LocalFlowFrameLease frame, AlgorithmInvocation invocation) =>
        LocalFlowImageAlgorithmAdapter.ExecuteLuminanceOrRawAsync(frame, invocation).AsTask().GetAwaiter().GetResult();
    public LocalRingGhostSavedResult Save(LocalRingGhostSaveRequest request) => LocalRingGhostResultPersistence.Save(request);
    public void Publish(string serialNumber, string nodeId, int zIndex, int masterId, MySqlConnectedEndpoint? endpoint) =>
        ResultMessageBus.Default.PublishPersisted(ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty, "Ghost",
            serialNumber, nodeId, zIndex, masterId, (int)ViewResultAlgType.Ghost, RequireEndpoint(endpoint));

    internal static MySqlConnectedEndpoint RequireEndpoint(MySqlConnectedEndpoint? endpoint) =>
        endpoint ?? throw new InvalidOperationException("圆环鬼影需要已连接的流程数据库来读取或保存结果。");
}

internal static class LocalRingGhostResultPersistence
{
    internal static AlgResultMasterModel CreateMaster(LocalRingGhostSaveRequest request, int batchId)
    {
        if (batchId <= 0) throw new ArgumentOutOfRangeException(nameof(batchId));
        request.Measurement.Validate();
        bool requiresReview = request.Measurement.PrimarySaturationWarning != null || request.Measurement.UnresolvedInnerRing != null;
        return new()
        {
            TId = null, TName = "LocalRingGhost", ImgFileType = ViewResultAlgType.Ghost,
            version = LocalRingGhostResult.ResultVersion, BatchId = batchId, Zindex = request.ZIndex,
            ImgFile = request.ImageFile, Params = JsonConvert.SerializeObject(request.Parameters),
            // Keep diagnostic measurements available without marking them valid for customer judgment.
            ResultCode = requiresReview ? 1 : 0,
            Result = request.Measurement.ResultWarning ?? request.Measurement.MeasurementStatus,
            TotalTime = request.TotalTime, CreateDate = DateTime.Now
        };
    }

    internal static DetailCommonModel CreateDetail(int masterId, string file) => new()
    {
        PId = masterId, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = file })
    };

    internal static LocalRingGhostSavedResult Save(LocalRingGhostSaveRequest request)
    {
        var endpoint = LocalRingGhostNodeServices.RequireEndpoint(request.DatabaseEndpoint);
        int batchId = LocalFlowResultPersistence.ResolveBatchId(request.Action, endpoint);
        AlgResultMasterModel master = CreateMaster(request, batchId);
        string directory = Path.GetFullPath(request.Directory);
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, $"RingGhost_{batchId}_{Guid.NewGuid():N}.json");
        bool created = false;
        try
        {
            using (FileStream stream = new(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                System.Text.Json.JsonSerializer.Serialize(stream, request.Measurement);
            }
            int id = SaveDatabaseCore(master, file, () => new SqlSugarLocalFlowResultTransaction<DetailCommonModel>(endpoint));
            return new(id, file);
        }
        catch (Exception error)
        {
            try { if (created) File.Delete(file); }
            catch (Exception cleanup) { throw new AggregateException("鬼影结果入库失败，清理结果文件也失败。", error, cleanup); }
            throw;
        }
    }

    internal static int SaveDatabaseCore(AlgResultMasterModel master, string file,
        Func<ILocalFlowResultTransaction<DetailCommonModel>> transactions) => LocalFlowResultPersistence.SaveAlgorithmResultWithDetailsCore(
            master, ViewResultAlgType.Ghost, id => new[] { CreateDetail(id, file) }, transactions);
}

[STNode("Flow_LocalAlgorithms", "圆环鬼影", CategoryOrder = 9910, NodeOrder = 80)]
[FlowEngineLib.FlowNodeDocumentation("定位主环和内侧鬼影环，用各环带在校准 Y 图上的平均亮度计算 GMR1、GMR2。",
    Usage = "优先使用校准的 Y 亮度，包括 CVCIE 和带可回放校正的 CVRAW。无亮度数据时测量原图相对信号。",
    Notes = "正常未检出时按配方输出零。已检出偏心内环但环带无法独立测量时，保留轮廓及初测值供现场复核。",
    TopicId = "algorithms.ring-ghost")]
public sealed class LocalRingGhostNode : LocalFlowNodeBase
{
    private readonly ILocalRingGhostNodeServices services;
    private string resultDirectory = "";
    private RingGhostOrderMapping orderMapping = RingGhostOrderMapping.OuterIsFirst;

    [Category("鬼影"), STNodeProperty("一阶/二阶对应", "默认按光波导直透光路将外圈记为一阶、内圈记为二阶；也可指定内圈一阶或按环带均值明暗排序。单环归一阶，正常未检出输出 0。", true)]
    public RingGhostOrderMapping OrderMapping { get => orderMapping; set { orderMapping = value; OnPropertyChanged(); } }
    [Category("保存"), PropertyEditorType(typeof(TextSelectFolderPropertiesEditor))]
    [STNodeProperty("结果目录", "保存计算结果文件，供 ARVRPro 解析和历史回看。留空自动使用本机 LocalAppData 下的 ColorVision/Results/RingGhost，无需配置。", true)]
    public string ResultDirectory { get => resultDirectory; set { resultDirectory = value ?? ""; OnPropertyChanged(); } }

    public LocalRingGhostNode() : this(new LocalRingGhostNodeServices()) { }
    internal LocalRingGhostNode(ILocalRingGhostNodeServices services) : base("圆环鬼影", "LocalRingGhost", "Ghost") => this.services = services;
    protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
    {
        var result = ExecuteSynchronously(action);
        return new()
        {
            Message = result.Measurement.ResultWarning ?? "Finish",
            Data = result.Measurement.GetOutputRatios()
        };
    }

    internal (LocalRingGhostSavedResult Saved, LocalRingGhostResult Measurement) ExecuteSynchronously(CVStartCFC action)
    {
        action.Data.Remove("GMR1"); action.Data.Remove("GMR2");
        action.Data.Remove("ReferenceRatio1Percent"); action.Data.Remove("ReferenceRatio2Percent");
        action.Data.Remove(LocalRingGhostResult.InitialGMR2Key);
        RingGhostOrderMapping mapping = OrderMapping;
        if (mapping == RingGhostOrderMapping.Unconfirmed || !Enum.IsDefined(mapping))
            throw new InvalidOperationException("请确定鬼影阶次对应规则。");
        string directory = string.IsNullOrWhiteSpace(ResultDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "Results", "RingGhost")
            : Path.GetFullPath(ResultDirectory.Trim());
        string nodeId = NodeID; int zIndex = ZIndex;
        var endpoint = LocalFlowResultPersistence.ResolveEndpoint(action);
        LocalFlowFrame? ownedFrame = null;
        LocalFlowFrame frame = ResolveFrame(action, endpoint, out ownedFrame, out string? imageFile);
        try
        {
            using var lease = frame.Acquire();
            if (!lease.IsFlipApplied) throw new InvalidOperationException("当前图像方向变换尚未完成。");
            var parameters = new RingGhostMeasurementParameters { OrderMapping = mapping };
            var timer = Stopwatch.StartNew();
            using AlgorithmResult algorithm = FlowNodeTiming.Run("Algorithm", () => services.Detect(lease,
                AlgorithmInvocation.Create(DisplayMetrologyIds.RingGhost, parameters)));
            if (algorithm.Status != AlgorithmResultStatus.Succeeded)
                throw new InvalidOperationException(string.Join(";", algorithm.Failures.Select(f => f.Code + ":" + f.Message)));
            var measurement = LocalRingGhostResult.FromAlgorithm(algorithm, lease.Metadata.Width, lease.Metadata.Height, mapping);
            var request = new LocalRingGhostSaveRequest(action, measurement, imageFile, directory, zIndex,
                (int)Math.Min(timer.ElapsedMilliseconds, int.MaxValue), new
                {
                    Algorithm = DisplayMetrologyIds.RingGhost.Value, FrameId = lease.FrameId, SourceMasterId = lease.MasterId,
                    Parameters = parameters, FirstOrderAlwaysPresent = true, NormalNonDetectionValue = 0
                }, endpoint);
            var saved = FlowNodeTiming.Run("PersistResult", () => services.Save(request));
            if (saved.MasterId <= 0 || string.IsNullOrWhiteSpace(saved.ResultFilePath)) throw new InvalidOperationException("鬼影结果保存返回无效记录。");
            if (ownedFrame != null) { action.SetCurrentFrame(ownedFrame); ownedFrame = null; }
            foreach (var ratio in measurement.GetOutputRatios())
                action.Data[ratio.Key] = ratio.Value;
            action.MasterValue(null, saved.MasterId, (int)ViewResultAlgType.Ghost);
            FlowNodeTiming.Run("PublishResult", () => services.Publish(action.SerialNumber, nodeId, zIndex, saved.MasterId, endpoint));
            return (saved, measurement);
        }
        finally { ownedFrame?.Dispose(); }
    }

    protected override string BuildRunPayload(CVStartCFC action) => JsonConvert.SerializeObject(new
    { ServiceName = NodeName, EventName = "Ghost", action.SerialNumber, OrderMapping, ResultDirectory });

    private LocalFlowFrame ResolveFrame(CVStartCFC action, MySqlConnectedEndpoint? endpoint, out LocalFlowFrame? ownedFrame, out string? imageFile)
    {
        ownedFrame = null; imageFile = null;
        if (TryGetCurrentInputImageFrame(action, out int masterId, out int resultType, out LocalFlowFrame? current))
        {
            FlowNodeTiming.Skip("OpenImage");
            imageFile = current.ResolveResultImageFilePath();
            return current;
        }
        if (masterId <= 0 || resultType is not (int)CVCommCore.CVResultType.Camera_Img and not (int)CVCommCore.CVResultType.Algorithm_Calibration)
            throw new InvalidOperationException("流程中没有可用的上游图像；请连接相机取图、校正或“加载图片”节点。");
        var input = FlowNodeTiming.Run("ResolveImageResult", () => services.GetImageResult(masterId, endpoint))
            ?? throw new InvalidOperationException($"找不到 IN 图像结果：{masterId}。");
        string[] files = new[] { input.FileUrl, input.RawFile }.OfType<string>().Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => Path.GetFullPath(f.Trim())).ToArray();
        string? file = files.FirstOrDefault(File.Exists) ?? files.FirstOrDefault();
        ownedFrame = FlowNodeTiming.Run("OpenImage", () =>
        {
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) throw new FileNotFoundException("鬼影原图不存在。", file);
            return services.LoadFrame(file);
        });
        ownedFrame.MasterId = masterId;
        imageFile = file;
        return ownedFrame;
    }
}
