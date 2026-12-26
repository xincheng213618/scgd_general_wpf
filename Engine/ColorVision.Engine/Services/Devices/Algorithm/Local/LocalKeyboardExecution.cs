using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using FlowEngineLib.Base;
using FlowEngineLib.Node.Algorithm;
using System;

namespace ColorVision.Engine.Services.Devices.Algorithm.Local;

internal sealed class LocalKeyboardExecution(CVMQTTRequest request, LocalFlowFrame source, KeyboardTemplate template,
    KeyboardAlgorithmLibrary library, MySqlConnectedEndpoint? endpoint) : FlowLocalExecution
{
    private const ViewResultAlgType ResultType = ViewResultAlgType.KB_Raw;
    private readonly FlowNodeTiming timing = new();
    private KeyboardCalculation? calculation;
    public override string? FailureMessage => calculation?.Failure?.Message;

    internal static bool CanRunLocally(AlgorithmKBNode node) =>
        string.IsNullOrEmpty(node.ImgFileName) && LocalServiceAlgorithmExecution.HasLocalImageSource(node)
        && KeyboardTemplate.Match(node.BuildTemp(), null, null) != null && KeyboardAlgorithmLibrary.TryOpen() != null;

    internal static LocalKeyboardExecution? TryCreate(CVStartCFC action, CVMQTTRequest request)
    {
        if (request.EventName != "KB" || request.Data is not KBParam data || !string.IsNullOrEmpty(data.ImgFileName)
            || data.MasterResultType != (int)CVCommCore.CVResultType.Camera_Img
            || !action.TryGetCurrentFrame(out var frame) || frame == null || !KeyboardCalculation.Supports(frame)
            || data.MasterId > 0 && data.MasterId != frame.MasterId) return null;
        var db = action.PersistResults ? LocalFlowResultPersistence.ResolveEndpoint(action) : null;
        if (action.PersistResults && db == null) return null;
        if (KeyboardTemplate.Match(data.TemplateParam, db, frame.Metadata) is not { } match || KeyboardAlgorithmLibrary.TryOpen() is not { } sdk) return null;
        return new(request, frame, match, sdk, db);
    }

    public override void Bind(CVStartCFC action)
    {
        if (action.SerialNumber != request.SerialNumber || !action.TryGetCurrentFrame(out var current) || current != source)
            throw new InvalidOperationException("KB 输入图像与本次流程不匹配。");
        calculation = new KeyboardCalculation(source, template, library, action.RuntimeResources.StopToken);
    }

    public override void Execute()
    {
        using var activation = timing.Activate();
        (calculation ?? throw new InvalidOperationException("KB 未绑定图像。")).Execute();
    }

    public override object Complete(CVStartCFC action)
    {
        using var activation = timing.Activate();
        action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
        if (action.ShouldStop || action.SerialNumber != request.SerialNumber || !action.TryGetCurrentFrame(out var current) || current != source)
            throw new OperationCanceledException("KB 输入图像已变更或流程已停止。");
        var result = calculation ?? throw new InvalidOperationException("KB 未绑定图像。");
        string? path = source.ResolveResultImageFilePath();
        int id = 0;
        string? png = null;
        if (action.PersistResults)
        {
            var database = endpoint ?? throw new InvalidOperationException("KB 结果缺少批次连接。");
            var master = result.Persist(database, request.DeviceCode, path, LocalFlowResultPersistence.ResolveBatchId(action, database), request.ZIndex);
            id = master.Id;
            png = master.ResultImagFile;
            ResultMessageBus.Default.PublishPersisted(ResultRoutes.LocalFlow, ResultKinds.Algorithm, request.DeviceCode,
                request.EventName, action.SerialNumber, request.DeviceNodeCode, request.ZIndex, id, (int)ResultType, database);
        }

        string? raw = result.RawFile;
        if (result.Failure == null)
        {
            var (frame, layout) = result.TakeOutput();
            try
            {
                frame.MasterId = id;
                action.SetRuntimeResource(KeyboardLayout.ResourceKey(frame.FrameId.ToString("N")), layout);
                action.SetCurrentFrame(frame);
            }
            catch { frame.Dispose(); throw; }
        }
        action.MasterValue(null, id, (int)ResultType);
        return new
        {
            MasterId = id, MasterResultType = (int)ResultType, ResultType = (int)ResultType, MasterResultCode = result.Failure?.Code,
            TemplateName = template.Name, ImgFileName = path, ResultFileName = png, ResultRawFile = raw, TotalTime = result.Elapsed,
            Backend = "Local", LibraryVersion = library.Version, SourceMasterId = source.MasterId,
            ImageRead = false, DatabasePersisted = action.PersistResults, Timing = timing.Finish()
        };
    }

    public override void Dispose() => calculation?.Dispose();
}
