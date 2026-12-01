using ColorVision.Core;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Images.FileFusion;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.FlowProcessing.Nodes;

public enum FileFusionInputMode { Folder, FileList }

// STN's default string[] descriptor uses commas as separators, which corrupts valid file names.
public sealed class FusionFileListDescriptor : STNodePropertyDescriptor
{
    protected override string GetStringFromValue(bool isLang = false) => JsonConvert.SerializeObject(PropertyInfo.GetValue(Node));
    protected override object GetValueFromString(string strText) => JsonConvert.DeserializeObject<string[]>(strText) ?? Array.Empty<string>();
}

internal sealed record LocalFileFusionResultData(int MasterId, int MasterResultType, string MasterValue,
    string FrameId, string ImageFilePath, int ImageCount, string ActualMode, long TotalTime);

[STNode("Flow_LocalAlgorithms", "景深融合", CategoryOrder = 9910, NodeOrder = 90)]
[FlowEngineLib.FlowNodeDocumentation("读取不同焦点的本地图片，按局部清晰度加权融合，保存融合图并交给下游图像节点。",
    Usage = "选择文件夹或按焦点顺序排列的文件列表，使用至少两张同尺寸、同通道的 8-bit 图片；确认结果目录后连接流程触发。",
    Notes = "IN 仅触发执行，图片取自节点文件配置；不会自动配准或采集焦点堆栈。流程保存图像记录需要已有批次和数据库。",
    TopicId = "ui.image-fusion")]
public sealed class LocalFileFusionNode : LocalFlowNodeBase
{
    private readonly IFileFusionServices services;
    private FileFusionInputMode inputMode;
    private string inputDirectory = string.Empty;
    private string[] files = Array.Empty<string>();
    private FileFusionMode mode;
    private string resultDirectory = string.Empty;
    private readonly FileFusionOptions options = new();

    [Category("景深融合")]
    [STNodeProperty("输入方式", "读取文件夹中的图片，或使用按焦点顺序排列的文件列表。", true)]
    public FileFusionInputMode InputMode { get => inputMode; set { inputMode = value; OnPropertyChanged(); } }

    [Category("景深融合")]
    [PropertyEditorType(typeof(TextSelectFolderPropertiesEditor))]
    [PropertyVisibility(nameof(InputMode), FileFusionInputMode.Folder)]
    [STNodeProperty("输入文件夹", "只读取直接子文件，按文件名自然排序；不递归子文件夹。", true)]
    public string InputDirectory { get => inputDirectory; set { inputDirectory = value ?? string.Empty; OnPropertyChanged(); } }

    [Category("景深融合")]
    [PropertyEditorType(typeof(CollectionJsonEditor))]
    [CollectionEditorType(typeof(TextSelectFilePropertiesEditor))]
    [PropertyVisibility(nameof(InputMode), FileFusionInputMode.FileList)]
    [STNodeProperty("有序文件列表", "使用列表顺序；至少两张同尺寸、同通道的 8-bit 图片。", true, DescriptorType = typeof(FusionFileListDescriptor))]
    public string[] Files { get => files; set { files = value ?? Array.Empty<string>(); OnPropertyChanged(); } }

    [Category("景深融合")]
    [STNodeProperty("计算模式", "自动模式对 2–4 张图片使用 CPU。启用 CUDA 后，两张起可手动选择 GPU 或 GPUAsync。", true)]
    public FileFusionMode Mode { get => mode; set { mode = value; OnPropertyChanged(); } }

    [Category("融合参数")]
    [STNodeProperty("清晰度窗口（像素）", "默认 5，3–31 的奇数。小窗口保留细节，大窗口使清晰度判断更平稳，但可能混合深度边缘。", true)]
    public int FocusWindow { get => options.FocusWindow; set { options.FocusWindow = value; OnPropertyChanged(); } }

    [Category("融合参数")]
    [STNodeProperty("选焦可信度阈值（dB）", "默认 13，范围 0–60。调低偏向最清晰帧，调高增加多帧混合以抑制噪声，但可能变软。", true)]
    public double Threshold { get => options.Threshold; set { options.Threshold = value; OnPropertyChanged(); } }

    [Category("融合高级参数")]
    [STNodeProperty("拟合取样间隔（帧）", "默认 2，范围 1–1024。不是电机步距，不跳过图片；少于 2×间隔+1 张时使用普通清晰度加权。", true)]
    public int FocusStep { get => options.FocusStep; set { options.FocusStep = value; OnPropertyChanged(); } }

    [Category("融合高级参数")]
    [STNodeProperty("可信度平滑窗口（像素）", "默认 3，3–31 的奇数。调大减少零散的选焦变化，但扩大区域过渡。", true)]
    public int ConsistencyWindow { get => options.ConsistencyWindow; set { options.ConsistencyWindow = value; OnPropertyChanged(); } }

    [Category("融合高级参数")]
    [STNodeProperty("选择性系数 α", "默认 0.2，范围 0.01–1。通常调小偏向最清晰帧，调大增加多帧混合；同时影响过渡和强度，建议保持默认。", true)]
    public double Alpha { get => options.Alpha; set { options.Alpha = value; OnPropertyChanged(); } }

    [Category("景深融合")]
    [PropertyEditorType(typeof(TextSelectFolderPropertiesEditor))]
    [STNodeProperty("结果目录", "留空保存到 LocalAppData/ColorVision/Results/Fusion；不得与输入图片所在目录相同。", true)]
    public string ResultDirectory { get => resultDirectory; set { resultDirectory = value ?? string.Empty; OnPropertyChanged(); } }

    public LocalFileFusionNode() : this(FileFusionServices.Instance) { }

    internal LocalFileFusionNode(IFileFusionServices services) : base("景深融合", "LocalFileFusion", "Fusion")
    {
        this.services = services;
    }

    protected override string GetCompactSummaryValue() => InputMode == FileFusionInputMode.Folder
        ? CompactValueOrDash(Path.GetFileName(InputDirectory)) : $"{Files.Length} 张 · {Mode}";

    protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action) => new() { Data = ExecuteSynchronously(action) };

    internal LocalFileFusionResultData ExecuteSynchronously(CVStartCFC action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!Enum.IsDefined(InputMode)) throw new InvalidOperationException("无效的融合输入方式。");
        string[] sourceFiles = InputMode == FileFusionInputMode.Folder ? FileFusion.GetFolderFiles(InputDirectory) : Files.ToArray();
        FileFusionMode selectedMode = Mode;
        FileFusionOptions selectedOptions = options with { };
        selectedOptions.Validate();
        string directory = ResolveOutputDirectory(ResultDirectory, sourceFiles);
        string nodeId = NodeID;
        int zIndex = ZIndex;
        using var stop = new FusionRunCancellation();
        string runKey = $"ColorVision.FileFusion.{Guid.NewGuid():N}";
        LocalFlowFrame? frame = null;
        try
        {
            action.RuntimeResources.Set(runKey, stop);
            EnsureRunning(action, stop.Token);
            bool persist = action.PersistResults;
            var batch = persist ? FlowNodeTiming.Run("ResolveBatch", () => services.ResolveBatch(action)) : default;
            FileFusionResult fusion = FlowNodeTiming.Run("Fusion", () => services.Execute(sourceFiles, selectedMode, stop.Token, selectedOptions));
            EnsureRunning(action, stop.Token);
            string outputPath = FlowNodeTiming.Run("SaveImage", () => SaveImage(fusion.Image, directory));
            EnsureRunning(action, stop.Token);
            frame = FlowNodeTiming.Run("OpenImage", () => LocalFrameFileService.Load(outputPath));
            var model = new MeasureResultImgModel
            {
                BatchId = batch.Id, ZIndex = zIndex, NDPort = -1, DeviceCode = null,
                RawFile = Path.GetFileName(outputPath), FileUrl = outputPath, FileType = 0,
                ResultCode = 0, Result = "ok", CreateDate = DateTime.Now,
                TotalTime = (int)Math.Min(fusion.TotalMs, int.MaxValue),
                ImgFrameInfo = JsonConvert.SerializeObject(new { bpp = 8, width = frame.Metadata.Width, height = frame.Metadata.Height, channels = frame.Metadata.Channels }),
                Params = JsonConvert.SerializeObject(new
                {
                    Algorithm = "FileFusion", Bpp = 8, Gain = 0, IsHDR = false, NDPort = -1,
                    ExpTime = new int[3], AvgCount = 1, FlipMode = -99,
                    RequestedMode = selectedMode.ToString(), ActualMode = fusion.ActualMode.ToString(),
                    InputFiles = fusion.Files, fusion.ValidationMs, fusion.NativeMs, fusion.ConvertMs, fusion.TotalMs,
                    FusionOptions = fusion.Options,
                }),
            };
            EnsureRunning(action, stop.Token);
            int masterId = persist ? FlowNodeTiming.Run("PersistResult", () => services.SaveResult(batch.Endpoint, model)) : 0;
            if (persist && masterId <= 0) throw new InvalidOperationException("保存景深融合图像记录失败。");
            model.Id = masterId;
            frame.MasterId = masterId;
            EnsureRunning(action, stop.Token);
            action.SetCurrentFrame(frame);
            string frameId = frame.FrameId.ToString("N");
            frame = null; // RuntimeResources owns the frame from this point.
            EnsureRunning(action, stop.Token);
            if (masterId > 0) FlowNodeTiming.Run("PublishResult", () => services.Publish(action, nodeId, zIndex, model, batch.Endpoint));
            EnsureRunning(action, stop.Token);
            action.MasterValue(outputPath, masterId, 100);
            return new(masterId, 100, outputPath, frameId, outputPath, fusion.Files.Count, fusion.ActualMode.ToString(), fusion.TotalMs);
        }
        finally
        {
            frame?.Dispose();
            action.RuntimeResources.Remove(runKey);
            stop.Complete();
        }
    }

    internal static string ResolveOutputDirectory(string configuredDirectory, IReadOnlyList<string> sourceFiles)
    {
        string directory = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "Results", "Fusion")
            : configuredDirectory);
        directory = Path.TrimEndingDirectorySeparator(directory);
        if (sourceFiles.Any(file => string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), directory, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("融合结果目录不能与输入图片目录相同，避免下次将结果再次作为输入。");
        return directory;
    }

    private static string SaveImage(BitmapSource image, string directory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"Fusion_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.png");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(stream);
        return path;
    }

    private static void EnsureRunning(CVStartCFC action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (action.RuntimeResources.IsDisposed || action.TryGetStopStatus(out _)) throw new OperationCanceledException("流程已停止。", token);
    }

    private sealed class FusionRunCancellation : IDisposable
    {
        private readonly object sync = new();
        private readonly CancellationTokenSource source = new();
        private bool completed;
        public CancellationToken Token => source.Token;
        public void Dispose() { lock (sync) { if (!completed) source.Cancel(); } }
        public void Complete() { lock (sync) { completed = true; source.Dispose(); } }
    }
}
