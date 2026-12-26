using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using FlowEngineLib;
using FlowEngineLib.Base;
using log4net;
using Newtonsoft.Json;
using ST.Library.UI;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.FlowProcessing.Nodes
{
    public abstract class LocalFlowNodeBase : CVCommonNode
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(LocalFlowNodeBase));
        private static readonly IReadOnlyDictionary<string, string> LegacyDefaultTitles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["本地关注点布点(Re)"] = "关注点布点(Re)",
            ["本地关注点布点(参数)"] = "关注点布点(参数)",
            ["本地校正"] = "校正",
            ["本地校正+实时 POI"] = "校正+实时 POI",
            ["本地相机取图"] = "相机取图",
            ["本地十字定位"] = "十字定位",
            ["九点十字 RGB 分离"] = "十字 RGB 分离",
            ["本地发光区定位(V2)"] = "发光区定位",
            ["本地FOV计算(V2)"] = "FOV计算",
            ["本地点阵畸变(V2)"] = "点阵畸变",
            ["本地模板匹配"] = "模板匹配",
            ["本地 POI"] = "POI",
            ["Local POI Layout (Remap)"] = "关注点布点(Re)",
            ["Local POI Layout (Parameters)"] = "关注点布点(参数)",
            ["Local Calibration"] = "校正",
            ["Local Calibration + Real-time POI"] = "校正+实时 POI",
            ["Local Camera Capture"] = "相机取图",
            ["Local POI"] = "POI",
            ["Local Template Matching"] = "模板匹配"
        };

        private sealed class LocalFlowInputSnapshot
        {
            public required CVStartCFC Action { get; init; }
            public int MasterId { get; init; } = -1;
            public int MasterResultType { get; init; } = -1;
            public string? MasterValue { get; init; }

            public string? ImageFilePath { get; init; }

            public static LocalFlowInputSnapshot Create(CVStartCFC action, string? imageFilePath = null)
            {
                int masterId = ReadActionInt(action, "MasterId");
                int masterResultType = ReadActionInt(action, "MasterResultType");
                action.Data.TryGetValue("MasterValue", out object? masterValue);
                return new LocalFlowInputSnapshot
                {
                    Action = new CVStartCFC(action),
                    ImageFilePath = imageFilePath,
                    MasterId = masterId,
                    MasterResultType = masterResultType,
                    MasterValue = masterValue?.ToString()
                };
            }
        }

        protected sealed class LocalNodeExecutionResult
        {
            public string Message { get; init; } = "Finish";
            public object? Data { get; init; }
        }

        protected const string LocalTopic = "LOCAL";
        private readonly string[] inputNames;
        private readonly object inputSync = new();
        private readonly ConditionalWeakTable<CVStartCFC, object> executionParameters = new();
        private readonly Dictionary<string, LocalFlowInputSnapshot?[]> pendingInputSets = new(StringComparer.Ordinal);
        private readonly ConditionalWeakTable<CVStartCFC, LocalFlowInputSnapshot[]> activeInputSets = new();
        private STNodeOption[] flowInputOptions = Array.Empty<STNodeOption>();
        private STNodeOption flowOutputOption = null!;
        protected string OperatorCode { get; }

        protected LocalFlowNodeBase(string title, string nodeType, string operatorName, params string[] inputNames)
            : base(title, nodeType, $"LOCAL.{nodeType}")
        {
            OperatorCode = operatorName;
            this.inputNames = inputNames.Length == 0 ? new[] { "IN" } : inputNames.ToArray();
            if (this.inputNames.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("本地节点输入端口名称不能为空。", nameof(inputNames));
            if (this.inputNames.Distinct(StringComparer.Ordinal).Count() != this.inputNames.Length) throw new ArgumentException("本地节点输入端口名称不能重复。", nameof(inputNames));
            AutoSize = false;
            Width = StandardNodeWidth;
            // Detached presets are rendered before the editor can measure the compact node.
            Height = this.inputNames.Length == 1 ? StandardNodeMinHeight : 85 + 15 * (this.inputNames.Length - 1);
        }

        public override void OnLoadNode(Dictionary<string, byte[]> dic)
        {
            base.OnLoadNode(dic);
            if (LegacyDefaultTitles.TryGetValue(Title, out string? currentTitle))
            {
                Title = Lang.Get(currentTitle);
            }
            else if (Title is "本地图片" or "Local Image")
            {
                Title = Properties.Resources.Engine_PG_LocalImage;
            }
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            flowInputOptions = new STNodeOption[inputNames.Length];
            for (int index = 0; index < inputNames.Length; index++)
            {
                STNodeOption input = InputOptions.Add(inputNames[index], typeof(CVStartCFC), bSingle: true);
                input.DataTransfer += m_in_start_DataTransfer;
                flowInputOptions[index] = input;
            }
            flowOutputOption = OutputOptions.Add("OUT", typeof(CVStartCFC), bSingle: false);
        }

        protected static string CompactValueOrDash(string? value) =>
            string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();

        protected static string FormatCompactRegion(Int32Rect region) =>
            region.IsEmpty || region.Width <= 0 || region.Height <= 0
                ? Lang.Get("全图")
                : $"{region.Width}×{region.Height}";

        protected virtual IReadOnlyList<string> GetCompactSummaryLines() => [GetCompactSummaryValue()];

        protected override void DrawCompactSummary(DrawingTools dt, string label, string value)
        {
            string[] lines = GetCompactSummaryLines()
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .Take(2)
                .ToArray();
            if (lines.Length == 0) return;

            const int horizontalPadding = 14;
            System.Drawing.Rectangle rectangle = new(
                Left + horizontalPadding,
                Top + TitleHeight,
                Math.Max(0, Width - horizontalPadding * 2),
                CompactSummaryHeight * lines.Length);
            System.Drawing.Graphics graphics = dt.Graphics;
            GraphicsState state = graphics.Save();
            System.Drawing.StringAlignment alignment = m_sf.Alignment;
            System.Drawing.StringAlignment lineAlignment = m_sf.LineAlignment;
            System.Drawing.StringFormatFlags formatFlags = m_sf.FormatFlags;
            System.Drawing.StringTrimming trimming = m_sf.Trimming;
            try
            {
                graphics.SetClip(rectangle, CombineMode.Intersect);
                graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                dt.SolidBrush.Color = ForeColor;
                m_sf.Alignment = System.Drawing.StringAlignment.Center;
                m_sf.LineAlignment = System.Drawing.StringAlignment.Center;
                m_sf.FormatFlags |= System.Drawing.StringFormatFlags.NoWrap;
                m_sf.Trimming = System.Drawing.StringTrimming.EllipsisCharacter;
                for (int index = 0; index < lines.Length; index++)
                {
                    System.Drawing.Rectangle lineRectangle = new(
                        rectangle.X,
                        rectangle.Y + CompactSummaryHeight * index,
                        rectangle.Width,
                        CompactSummaryHeight);
                    graphics.DrawString(lines[index], Font, dt.SolidBrush, lineRectangle, m_sf);
                }
            }
            finally
            {
                m_sf.Alignment = alignment;
                m_sf.LineAlignment = lineAlignment;
                m_sf.FormatFlags = formatFlags;
                m_sf.Trimming = trimming;
                graphics.Restore(state);
            }
        }

        private void m_in_start_DataTransfer(object sender, STNodeOptionEventArgs e)
        {
            if (inputNames.Length > 1)
            {
                HandleMultiInput(sender as STNodeOption, e);
                return;
            }
            if (e.Status != ConnectionStatus.Connected || !HasData(e))
            {
                flowOutputOption.TransferData(e.Data);
                return;
            }
            if (e.Data is not CVStartCFC start)
            {
                flowOutputOption.TransferData(e.Data);
                return;
            }

            start.NormalizeStopStatus();
            if (!start.IsRunning)
            {
                flowOutputOption.TransferData(start);
                return;
            }

            LocalFlowInputSnapshot input = CaptureInput(start);
            BeginExecution(input.Action, new[] { input });
        }

        protected string ResolveInputImageFilePath(CVStartCFC action, int inputIndex)
            => ResolveInputImageFilePath(action, inputIndex, LocalFlowResultPersistence.ResolveEndpoint(action));

        private protected string ResolveInputImageFilePath(CVStartCFC action, int inputIndex, MySqlConnectedEndpoint? endpoint)
            => ResolveInputImageFilePath(action, inputIndex, id => endpoint == null ? null : MeasureImgResultDao.ReadResult(endpoint, id));

        private string ResolveInputImageFilePath(CVStartCFC action, int inputIndex, Func<int, MeasureResultImgModel?> lookup)
        {
            if (activeInputSets.TryGetValue(action, out LocalFlowInputSnapshot[]? inputs)
                && inputIndex >= 0 && inputIndex < inputs.Length && action.IsSameExecutionIteration(inputs[inputIndex].Action)
                && !string.IsNullOrWhiteSpace(inputs[inputIndex].ImageFilePath))
                return inputs[inputIndex].ImageFilePath!;
            if (!TryGetInputMasterResult(action, inputIndex, out int masterId, out int masterResultType, out _) || masterId <= 0)
            {
                return string.Empty;
            }
            if (masterResultType is not (int)CVCommCore.CVResultType.Camera_Img
                and not (int)CVCommCore.CVResultType.Algorithm_Calibration)
            {
                throw new InvalidOperationException($"图像输入端接收到的不是图像结果：MasterId={masterId}，ResultType={masterResultType}。请检查图像节点的连接。");
            }

            MeasureResultImgModel? imageResult = lookup(masterId);
            if (imageResult == null) return string.Empty;
            string? firstCandidate = null;
            foreach (string? candidate in new[] { imageResult.FileUrl, imageResult.RawFile })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                firstCandidate ??= candidate;
                string fullPath = Path.GetFullPath(candidate);
                if (File.Exists(fullPath)) return fullPath;
            }
            return string.IsNullOrWhiteSpace(firstCandidate) ? string.Empty : Path.GetFullPath(firstCandidate);
        }

        protected bool TryGetInputMasterResult(CVStartCFC action, int inputIndex, out int masterId, out int masterResultType, out string? masterValue)
        {
            masterId = -1;
            masterResultType = -1;
            masterValue = null;
            if (!activeInputSets.TryGetValue(action, out LocalFlowInputSnapshot[]? inputs)
                || !action.IsSameExecutionIteration(inputs[0].Action)
                || inputIndex < 0
                || inputIndex >= inputs.Length)
            {
                return false;
            }

            LocalFlowInputSnapshot input = inputs[inputIndex];
            masterId = input.MasterId;
            masterResultType = input.MasterResultType;
            masterValue = input.MasterValue;
            return true;
        }

        private protected bool TryGetCurrentInputImageFrame(CVStartCFC action, out int masterId, out int masterResultType,
            [NotNullWhen(true)] out LocalFlowFrame? frame)
        {
            if (!TryGetInputMasterResult(action, 0, out masterId, out masterResultType, out _))
            {
                masterId = ReadActionInt(action, "MasterId");
                masterResultType = ReadActionInt(action, "MasterResultType");
            }

            // Measurements can publish a new result ID without changing the input image.
            bool hasPersistedImage = masterId > 0 && masterResultType is
                (int)CVCommCore.CVResultType.Camera_Img or (int)CVCommCore.CVResultType.Algorithm_Calibration;
            if (action.TryGetCurrentFrame(out frame) && frame != null && (!hasPersistedImage || frame.MasterId == masterId))
                return true;

            frame = null;
            return false;
        }

        // A persisted camera/calibration result puts its CIE file first. The light-area result
        // instead stores the image used for detection, which can also be a calibrated image.
        private protected string ResolveLuminanceOrRawImageFile(CVStartCFC action, MySqlConnectedEndpoint? endpoint, int sourceId, int resultType)
        {
            string? path = resultType == (int)ViewResultAlgType.FindLightArea && endpoint != null && sourceId > 0
                ? ReadLightAreaImageFile(endpoint, sourceId)
                : ResolveInputImageFilePath(action, 0, endpoint);
            if (!File.Exists(path)) throw new FileNotFoundException("找不到原图，请连接相机取图、校正、寻找发光区或加载图片节点。", path);
            return path;
        }

        // RAW measurements must prefer the original frame over a CIE result or display preview.
        private protected static string? ResolveRawImageFile(MySqlConnectedEndpoint? endpoint, int sourceId, int resultType)
        {
            const string missing = "请连接相机取图、寻找发光区或“加载图片”节点以取得原图。";
            if (endpoint == null || sourceId <= 0) throw new InvalidOperationException(missing);
            if (resultType is (int)CVCommCore.CVResultType.Camera_Img or (int)CVCommCore.CVResultType.Algorithm_Calibration)
            {
                var source = MeasureImgResultDao.ReadResult(endpoint, sourceId)
                    ?? throw new InvalidOperationException($"找不到输入图像记录 {sourceId}。");
                return new[] { source.RawFile, source.FileUrl }.FirstOrDefault(IsReadable);
            }
            if (resultType == (int)ViewResultAlgType.FindLightArea)
            {
                string? path = ReadLightAreaImageFile(endpoint, sourceId);
                return IsReadable(path) ? path : null;
            }
            throw new InvalidOperationException(missing);

            static bool IsReadable(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path)
                && !string.Equals(Path.GetExtension(path), ".cvcie", StringComparison.OrdinalIgnoreCase);
        }

        private static string? ReadLightAreaImageFile(MySqlConnectedEndpoint endpoint, int sourceId)
        {
            using var db = endpoint.CreateDbClient();
            var lightArea = db.Queryable<AlgResultMasterModel>().InSingle(sourceId)
                ?? throw new InvalidOperationException($"找不到上游发光区记录 {sourceId}。");
            return lightArea.ImgFile;
        }

        private static int ReadActionInt(CVStartCFC action, string key)
        {
            if (!action.Data.TryGetValue(key, out object? value) || value == null) return -1;
            try { return Convert.ToInt32(value); }
            catch { return -1; }
        }

        protected CVStartCFC? GetInputActionSnapshot(CVStartCFC action, int inputIndex)
            => activeInputSets.TryGetValue(action, out LocalFlowInputSnapshot[]? inputs)
                && inputIndex >= 0 && inputIndex < inputs.Length && action.IsSameExecutionIteration(inputs[inputIndex].Action)
                ? inputs[inputIndex].Action : null;

        private void HandleMultiInput(STNodeOption? sender, STNodeOptionEventArgs e)
        {
            if (sender == null || e.Status != ConnectionStatus.Connected) return;
            if (!HasData(e))
            {
                ClearPendingInputs();
                flowOutputOption.TransferData(null);
                return;
            }
            if (e.Data is not CVStartCFC start) return;

            start.NormalizeStopStatus();
            if (!start.IsRunning)
            {
                ClearPendingInputs(start);
                flowOutputOption.TransferData(start);
                return;
            }

            int inputIndex = Array.IndexOf(flowInputOptions, sender);
            if (inputIndex < 0) throw new InvalidOperationException("无法识别本地节点输入端口。");
            LocalFlowInputSnapshot[]? readyInputs = null;
            lock (inputSync)
            {
                if (start.IsRetired) return;
                if (!pendingInputSets.TryGetValue(start.SerialNumber, out LocalFlowInputSnapshot?[]? inputs))
                {
                    inputs = new LocalFlowInputSnapshot?[inputNames.Length];
                    pendingInputSets.Add(start.SerialNumber, inputs);
                }
                else if (inputs.Any(input => input != null && !start.IsSameExecutionIteration(input.Action)))
                {
                    Array.Clear(inputs);
                }
                inputs[inputIndex] = CaptureInput(start);
                if (inputs.All(input => input != null))
                {
                    readyInputs = inputs.Select(input => input!).ToArray();
                    pendingInputSets.Remove(start.SerialNumber);
                }
            }

            if (readyInputs != null && !start.IsRetired)
            {
                BeginExecution(readyInputs[0].Action, readyInputs);
            }
        }

        private static LocalFlowInputSnapshot CaptureInput(CVStartCFC start)
        {
            return LocalFlowInputSnapshot.Create(start);
        }

        private void BeginExecution(CVStartCFC start, LocalFlowInputSnapshot[] inputs)
        {
            CVTransAction transaction = new(start);
            string diagnosticMessageId = Guid.NewGuid().ToString("N");
            activeInputSets.Add(start, inputs);
            Exception? preparationError = null;
            string payload;
            try
            {
                object? parameters = CaptureExecutionParameters(start);
                if (parameters != null) executionParameters.Add(start, parameters);
                payload = BuildRunPayload(start);
            }
            catch (Exception ex)
            {
                preparationError = ex;
                payload = JsonConvert.SerializeObject(new { DeviceNodeCode = NodeID, Error = ex.Message });
            }
            PublishNodeRun(new FlowEngineNodeRunEventArgs
            {
                SerialNumber = start.SerialNumber,
                SendTopic = LocalTopic,
                SendMsgId = diagnosticMessageId,
                SendEventName = OperatorCode,
                SendPayload = payload
            });

            _ = Task.Run(() => ExecuteCore(transaction, preparationError, diagnosticMessageId));
        }

        private void ClearPendingInputs(CVStartCFC? action = null)
        {
            lock (inputSync)
            {
                if (action == null)
                {
                    pendingInputSets.Clear();
                }
                else
                {
                    if (pendingInputSets.TryGetValue(action.SerialNumber, out LocalFlowInputSnapshot?[]? inputs)
                        && inputs.Any(input => input != null && ReferenceEquals(action.RuntimeResources, input.Action.RuntimeResources)))
                        pendingInputSets.Remove(action.SerialNumber);
                }
            }
        }

        protected abstract LocalNodeExecutionResult ExecuteLocal(CVStartCFC action);

        private string? compatibilityNodeId;
        protected string ExecutionNodeId => compatibilityNodeId ?? NodeID;

        // Old service nodes retain their own lifecycle and delegate the work to the existing local node.
        internal FlowLocalExecution CreateCompatibilityExecution(CVMQTTRequest request, string? imageFilePath, params CVStartCFC[] inputs)
        {
            compatibilityNodeId = request.DeviceNodeCode;
            ZIndex = request.ZIndex;
            return new CompatibilityExecution(this, request.SerialNumber, imageFilePath, inputs);
        }

        private sealed class CompatibilityExecution(LocalFlowNodeBase node, string serialNumber, string? imageFilePath, CVStartCFC[] inputs) : FlowLocalExecution
        {
            private CVStartCFC action = null!;
            private LocalFlowFrameLease? imageLease;
            private object? result;
            public override bool UseNodeTimeout => false;

            public override void Bind(CVStartCFC owner)
            {
                action = new CVStartCFC(owner);
                CVStartCFC image = inputs.Length > 0 ? inputs[0] : owner;
                action.Data.Remove(LocalFlowFrameRuntime.FrameIdDataKey);
                if (string.IsNullOrWhiteSpace(imageFilePath) && image.TryAcquireCurrentFrame(out imageLease))
                    action.Data[LocalFlowFrameRuntime.FrameIdDataKey] = imageLease!.FrameId.ToString("N");
            }

            public override void Execute()
            {
                action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
                LocalFlowInputSnapshot[] snapshots = (inputs.Length > 0 ? inputs : new[] { action })
                    .Select((input, index) => LocalFlowInputSnapshot.Create(input, index == 0 ? imageFilePath : null)).ToArray();
                node.activeInputSets.Add(action, snapshots);
                try { result = node.ExecuteLocal(action).Data; }
                finally { node.activeInputSets.Remove(action); }
            }

            public override object? Complete(CVStartCFC owner)
            {
                owner.RuntimeResources.StopToken.ThrowIfCancellationRequested();
                if (owner.ShouldStop) throw new OperationCanceledException("流程已停止，本地结果不再交接。");
                if (owner.SerialNumber != serialNumber) throw new InvalidOperationException("本地结果与当前流程批次不匹配。");
                owner.Data = action.Data;
                return result;
            }

            public override void Dispose() => imageLease?.Dispose();
        }

        protected virtual object? CaptureExecutionParameters(CVStartCFC action) => null;

        protected T GetExecutionParameters<T>(CVStartCFC action) where T : class
            => executionParameters.TryGetValue(action, out object? parameters) && parameters is T typed
                ? typed : throw new InvalidOperationException("节点的本次执行参数尚未准备。");

        protected virtual string BuildRunPayload(CVStartCFC action)
        {
            return JsonConvert.SerializeObject(new { ServiceName = NodeName, EventName = OperatorCode, action.SerialNumber });
        }

        private void ExecuteCore(CVTransAction transaction, Exception? preparationError, string diagnosticMessageId)
        {
            var timing = new FlowNodeTiming();
            using var activation = timing.Activate();
            try
            {
                if (transaction.trans_action.ShouldStop) return;
                if (preparationError != null) throw preparationError;
                LocalNodeExecutionResult result = FlowNodeTiming.Run("ExecuteLocal", () => ExecuteLocal(transaction.trans_action));
                if (transaction.trans_action.RuntimeResources.IsDisposed) return;
                CVServerResponse response = new(transaction.trans_action.SerialNumber, ActionStatusEnum.Finish, result.Message, OperatorCode, result.Data);
                transaction.trans_action.AddResult(GetLocalNodeName(), response, transaction.startTime);
                TransferEnd(transaction, response, 0, timing, diagnosticMessageId);
            }
            catch (Exception ex)
            {
                CVStartCFC action = transaction.trans_action;
                if (action.RuntimeResources.IsDisposed) return;
                action.Failed(ex.Message, GetLocalNodeName(), transaction.startTime, NodeID);
                CVServerResponse response = new(action.SerialNumber, ActionStatusEnum.Failed, ex.Message, OperatorCode, null);
                TransferEnd(transaction, response, -1, timing, diagnosticMessageId);
            }
            finally
            {
                executionParameters.Remove(transaction.trans_action);
                activeInputSets.Remove(transaction.trans_action);
            }
        }

        private void TransferEnd(CVTransAction transaction, CVServerResponse response, int statusCode, FlowNodeTiming timing, string diagnosticMessageId)
        {
            PublishNodeEnd(new FlowEngineNodeEndEventArgs
            {
                SerialNumber = transaction.trans_action.SerialNumber,
                RecvTopic = LocalTopic,
                RecvMsgId = diagnosticMessageId,
                RecvEventName = response.EventName,
                RecvStatusCode = statusCode,
                RecvStatusMessage = response.Message,
                RecvPayload = timing.SerializePayload(response.Data)
            });
            flowOutputOption.TransferData(transaction.trans_action);
        }

        private void PublishNodeRun(FlowEngineNodeRunEventArgs args)
        {
            foreach (FlowEngineNodeRunEvent handler in nodeRunEvent?.GetInvocationList().Cast<FlowEngineNodeRunEvent>() ?? Enumerable.Empty<FlowEngineNodeRunEvent>())
            {
                try
                {
                    handler(this, args);
                }
                catch (Exception ex)
                {
                    log.Error($"[{ToShortString()}] local node-run subscriber failed", ex);
                }
            }
        }

        private void PublishNodeEnd(FlowEngineNodeEndEventArgs args)
        {
            foreach (FlowEngineNodeEndEvent handler in nodeEndEvent?.GetInvocationList().Cast<FlowEngineNodeEndEvent>() ?? Enumerable.Empty<FlowEngineNodeEndEvent>())
            {
                try
                {
                    handler(this, args);
                }
                catch (Exception ex)
                {
                    log.Error($"[{ToShortString()}] local node-end subscriber failed", ex);
                }
            }
        }

        private string GetLocalNodeName() => $"{base.Title}.{NodeName}";
    }
}
