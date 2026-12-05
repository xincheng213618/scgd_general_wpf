using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Algorithm.LocalMtf;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeEditor;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;

namespace ColorVision.Engine.FlowProcessing.Nodes;

internal sealed record LocalMtfPersistenceRequest(CVStartCFC Action, string TemplateName, string? ImageFilePath,
    int ZIndex, int TotalTime, object Parameters, JObject Result, string ResultDirectory, MySqlConnectedEndpoint DatabaseEndpoint);
internal sealed record LocalMtfPersistenceResult(int MasterId, string ResultFilePath);
internal sealed record LocalMtfNodeResultData(int MasterId, int SourceMasterId, int PoiSourceMasterId,
    string? ImageFilePath, string ResultFilePath, int TotalTime)
{
    public int MasterResultType => (int)ViewResultAlgType.MTF;
}

internal interface ILocalMtfNodeServices
{
    LocalRealPoiParameters LoadPoi(int masterId, int resultType, MySqlConnectedEndpoint endpoint);
    LocalFlowFrame LoadFrame(string path);
    JObject Calculate(HImage image, StripeMtfParameters parameters, MtfRoi[] regions);
    LocalMtfPersistenceResult Persist(LocalMtfPersistenceRequest request);
    void Publish(string serialNumber, string nodeId, int zIndex, int masterId, MySqlConnectedEndpoint endpoint);
}

internal sealed class LocalMtfNodeServices : ILocalMtfNodeServices
{
    public static LocalMtfNodeServices Instance { get; } = new();
    public LocalRealPoiParameters LoadPoi(int masterId, int resultType, MySqlConnectedEndpoint endpoint)
        => LocalRealPoiInputResolver.Resolve(masterId, resultType, "IN_IMG", endpoint);
    public LocalFlowFrame LoadFrame(string path) => LocalFrameFileService.Load(path);
    public JObject Calculate(HImage image, StripeMtfParameters parameters, MtfRoi[] regions) => StripeMtfAnalyzer.Calculate(image, parameters, regions);
    public LocalMtfPersistenceResult Persist(LocalMtfPersistenceRequest request) => LocalMtfResultPersistence.Save(request);
    public void Publish(string serialNumber, string nodeId, int zIndex, int masterId, MySqlConnectedEndpoint endpoint) => ResultMessageBus.Default.PublishPersisted(
        ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty, "MTF", serialNumber, nodeId, zIndex, masterId, (int)ViewResultAlgType.MTF, endpoint);
}

internal static class LocalMtfResultPersistence
{
    public static LocalMtfPersistenceResult Save(LocalMtfPersistenceRequest request)
    {
        int batchId = LocalFlowResultPersistence.ResolveBatchId(request.Action, request.DatabaseEndpoint);
        AlgResultMasterModel master = CreateMaster(request, batchId);
        string directory = string.IsNullOrWhiteSpace(request.ResultDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "Results", "MTF")
            : Path.GetFullPath(request.ResultDirectory.Trim());
        return SaveCore(master, request.Result, directory, () => new SqlSugarLocalFlowResultTransaction<DetailCommonModel>(request.DatabaseEndpoint));
    }

    internal static AlgResultMasterModel CreateMaster(LocalMtfPersistenceRequest request, int batchId)
    {
        if (batchId <= 0) throw new ArgumentOutOfRangeException(nameof(batchId));
        return new AlgResultMasterModel
        {
            TName = request.TemplateName, ImgFile = request.ImageFilePath, ImgFileType = ViewResultAlgType.MTF,
            version = "2.0", BatchId = batchId, Zindex = request.ZIndex, DeviceCode = null,
            Params = JsonConvert.SerializeObject(request.Parameters), ResultCode = 0, Result = "ok",
            TotalTime = request.TotalTime, CreateDate = DateTime.Now
        };
    }

    internal static LocalMtfPersistenceResult SaveCore(AlgResultMasterModel master, JObject result, string directory,
        Func<ILocalFlowResultTransaction<DetailCommonModel>> transactionFactory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"MTF_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.json");
        string temporary = path + ".tmp";
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (StreamWriter writer = new(stream, new UTF8Encoding(false))) writer.Write(result.ToString(Formatting.Indented));
            File.Move(temporary, path);
            int masterId = LocalFlowResultPersistence.SaveAlgorithmResultWithDetailsCore(master, ViewResultAlgType.MTF,
                id => new[] { new DetailCommonModel { PId = id, ResultJson = JsonConvert.SerializeObject(new { ResultFileName = path }) } }, transactionFactory);
            return new(masterId, path);
        }
        catch (Exception saveException)
        {
            try { File.Delete(temporary); File.Delete(path); }
            catch (Exception cleanupException) { throw new AggregateException("保存 MTF 结果失败，且清理结果文件失败。", saveException, cleanupException); }
            throw;
        }
    }
}

[STNode("Flow_LocalAlgorithms", "MTF计算(V2)", CategoryOrder = 9910, NodeOrder = 60)]
[FlowEngineLib.FlowNodeDocumentation("在原始灰度测量框内计算条纹亮暗对比度，支持单独 H、V 与四部图案。",
    Usage = "图像连接 IN_IMG，布点结果或 Start 连接 IN_POI；直接编辑算法参数并核对输出比例或百分数。",
    Notes = "只接收方向已确定的 8/16 位 RAW。此条纹对比度不生成斜边 SFR 曲线或 MTF50。",
    TopicId = "algorithms.stripe-mtf")]
public sealed class LocalMtfNode : LocalFlowNodeBase
{
    private readonly ILocalMtfNodeServices services;
    private string resultName = "MTF_HV";
    private string parameterJson = "{}";
    private Int32Rect searchRegion = Int32Rect.Empty;
    private string resultDirectory = string.Empty;

    [Category("本地 MTF")]
    [PropertyEditorType(typeof(LocalMtfConfigurationEditor))]
    [STNodeProperty("算法参数", "与 ImageView 共用的本地条纹算法参数，不使用数据库模板。", true)]
    public string ParameterJson { get => parameterJson; set { parameterJson = value ?? "{}"; OnPropertyChanged(); } }

    [Category("本地 MTF")]
    [STNodeProperty("结果名称", "仅用于原 MTF 2.0 主记录的名称，不查询模板。", true)]
    public string ResultName { get => resultName; set { resultName = value ?? string.Empty; OnPropertyChanged(); } }

    [Category("本地 MTF")]
    [STNodeProperty("测量区域", "IN_POI 有结果时使用布点矩形；否则使用本矩形，0,0,0,0 表示整图。单向为测量框，四部为一组图案搜索框。", true, DescriptorType = typeof(Int32RectNodePropertyDescriptor))]
    public Int32Rect SearchRegion { get => searchRegion; set { searchRegion = value; OnPropertyChanged(); } }

    [Category("本地 MTF")]
    [PropertyEditorType(typeof(TextSelectFolderPropertiesEditor))]
    [STNodeProperty("结果目录", "留空保存到当前用户 LocalAppData 下 ColorVision\\Results\\MTF。", true)]
    public string ResultDirectory { get => resultDirectory; set { resultDirectory = value ?? string.Empty; OnPropertyChanged(); } }

    public LocalMtfNode() : this(LocalMtfNodeServices.Instance) { }
    internal LocalMtfNode(ILocalMtfNodeServices services) : base("MTF计算(V2)", "LocalMTF", "MTF", "IN_IMG", "IN_POI")
        => this.services = services ?? throw new ArgumentNullException(nameof(services));

    protected override string GetCompactSummaryValue() => CompactValueOrDash(ResultName);
    protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action) => new() { Data = ExecuteSynchronously(action) };

    internal LocalMtfNodeResultData ExecuteSynchronously(CVStartCFC action)
    {
        string templateName = ResultName.Trim();
        string outputDirectory = ResultDirectory, nodeId = NodeID;
        Int32Rect configuredRegion = SearchRegion;
        int zIndex = ZIndex;
        if (templateName.Length == 0) throw new InvalidOperationException("请填写 MTF 结果名称。");
        StripeMtfParameters parameters = StripeMtfParameters.FromJson(ParameterJson);
        MySqlConnectedEndpoint endpoint = LocalFlowResultPersistence.ResolveEndpoint(action)
            ?? throw new InvalidOperationException("保存本地 MTF 流程结果需要已验证的 MySQL 连接。");
        _ = TryGetInputMasterResult(action, 1, out int poiMasterId, out int poiResultType, out _);
        LocalRealPoiParameters? poi = poiMasterId > 0 ? services.LoadPoi(poiMasterId, poiResultType, endpoint) : null;
        LocalFlowFrame? ownedFrame = null;
        try
        {
            if (!TryGetCurrentInputImageFrame(action, out int imageMasterId, out _, out LocalFlowFrame? frame))
            {
                string path = ResolveInputImageFilePath(action, 0, endpoint);
                if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("IN_IMG 没有本地图像帧或已保存的图像结果。");
                frame = ownedFrame = FlowNodeTiming.Run("OpenImage", () => services.LoadFrame(path));
                frame.MasterId = imageMasterId;
            }
            using LocalFlowFrameLease lease = frame.Acquire();
            if (!lease.IsFlipApplied) throw new InvalidOperationException("MTF 输入图像的方向变换尚未完成。");
            if (lease.Metadata.PrimaryBufferKind != LocalFrameBufferKind.CvRaw)
                throw new NotSupportedException("本地 MTF 2.0 当前只接收 RAW 图像；请连接相机或本地图片输出。");
            HImage image = LocalFindLuminousAreaNode.CreateBorrowedImage(lease);
            MtfRoi[] regions;
            if (poi != null) regions = LocalMtfRoiAdapter.BuildRegions(poi.Poi.PoiPoints, image.cols, image.rows);
            else
            {
                RoiRect configured = LocalFindLuminousAreaNode.ResolveRoi(configuredRegion, image.cols, image.rows);
                regions = [new("Center", configured.X, configured.Y,
                    configured.Width == 0 ? image.cols : configured.Width, configured.Height == 0 ? image.rows : configured.Height)];
            }
            string? imageFile = frame.ResolveResultImageFilePath();
            Stopwatch timer = Stopwatch.StartNew();
            JObject result = FlowNodeTiming.Run("CalculateMTF", () => services.Calculate(image, parameters, regions));
            timer.Stop();
            int elapsed = checked((int)Math.Min(timer.ElapsedMilliseconds, int.MaxValue));
            var audit = new
            {
                Algorithm = "StripeMtf", StripeMtfAnalyzer.FormulaVersion, SourceMasterId = lease.MasterId,
                POISourceMasterId = poi?.SourceMasterId ?? 0, Parameters = parameters.ToJson(), RoiRects = regions,
                ImageWidth = image.cols, ImageHeight = image.rows, Bpp = image.depth, Channels = image.channels,
                ImageRead = ownedFrame != null, MemoryOnly = string.IsNullOrWhiteSpace(imageFile)
            };
            LocalMtfPersistenceResult saved = FlowNodeTiming.Run("SaveResult", () => services.Persist(
                new(action, templateName, imageFile, zIndex, elapsed, audit, result, outputDirectory, endpoint)));
            if (saved.MasterId <= 0 || string.IsNullOrWhiteSpace(saved.ResultFilePath)) throw new InvalidOperationException("MTF 结果持久化未返回有效记录。");
            if (ownedFrame != null)
            {
                action.SetCurrentFrame(ownedFrame);
                ownedFrame = null;
            }
            FlowNodeTiming.Run("PublishResult", () => services.Publish(action.SerialNumber, nodeId, zIndex, saved.MasterId, endpoint));
            action.Data["LocalMtfResultFile"] = saved.ResultFilePath;
            action.MasterValue(null, saved.MasterId, (int)ViewResultAlgType.MTF);
            return new(saved.MasterId, lease.MasterId, poi?.SourceMasterId ?? 0, imageFile, saved.ResultFilePath, elapsed);
        }
        finally { ownedFrame?.Dispose(); }
    }

    protected override string BuildRunPayload(CVStartCFC action) => JsonConvert.SerializeObject(new
    {
        ServiceName = NodeName, EventName = OperatorCode, action.SerialNumber, ResultName, ParameterJson, SearchRegion, ResultDirectory
    });
}
