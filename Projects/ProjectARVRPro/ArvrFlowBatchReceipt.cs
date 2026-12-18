using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using FlowEngineLib;
using SqlSugar;

namespace ProjectARVRPro;

internal sealed class ArvrFlowBatchReceipt
{
    private Task<FlowEngineRun>? _start;
    private CancellationTokenSource? _stop;
    private bool _userStopRequested;

    internal ArvrFlowBatchReceipt(MeasureBatchModel batch, Func<SqlSugarClient> openDatabase)
    {
        if (batch.Id <= 0 || string.IsNullOrWhiteSpace(batch.Code))
            throw new InvalidOperationException("创建 ARVR 流程批次未返回有效的批次 ID 和批次号。");

        Batch = batch;
        BatchId = batch.Id;
        Code = batch.Code;
        OpenDatabase = openDatabase;
    }

    internal MeasureBatchModel Batch { get; }
    internal int BatchId { get; }
    internal string Code { get; }
    internal Func<SqlSugarClient> OpenDatabase { get; }

    internal static ArvrFlowBatchReceipt Insert(MeasureBatchModel batch) =>
        new(batch, BatchResultMasterDao.Instance.InsertForFlow(batch));

    internal Task<FlowEngineRun> StartAsync(FlowEngineControl engine, TimeSpan? executionTimeout = null, CancellationToken cancellationToken = default)
    {
        if (_start != null)
            throw new InvalidOperationException("该 ARVR 流程批次已经启动。");
        // Only this batch can be stopped, even after the engine accepts another run with the same code.
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        return _start = engine.StartMeasurementAsync(engine.GetStartNodeName(), Code, Batch, executionTimeout, _stop.Token);
    }

    internal async Task<FlowRunResult> AwaitCompletionAsync(FlowEngineRun run)
    {
        // Even an immediately completed flow must let the dispatcher leave the start guard first.
        var terminal = await run.Completion.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
        return StationResult(terminal);
    }

    internal void RequestUserStop()
    {
        if (_stop is not { IsCancellationRequested: false }) return;
        _userStopRequested = true;
        _stop.Cancel();
    }

    internal async Task<FlowRunResult?> StopAsync()
    {
        _stop?.Cancel();
        if (_start == null || _start.IsFaulted || _start.IsCanceled)
            return null;

        // Closing the window must not wait for the UI dispatcher.
        FlowEngineRun run = await _start.ConfigureAwait(false);
        return StationResult(await run.Completion.ConfigureAwait(false));
    }

    private FlowRunResult StationResult(FlowRunResult result)
    {
        if (!string.Equals(result.SerialNumber, Code, StringComparison.Ordinal))
            throw new InvalidOperationException("流程终态与当前 ARVR 批次号不匹配。");
        return result.Status == FlowStatus.Canceled
            ? result with { Message = _userStopRequested ? "用户停止测试" : "测试已取消" }
            : result;
    }

    internal void SetOutcome(FlowRunResult outcome, long elapsedMilliseconds)
    {
        _stop?.Dispose();
        _stop = null;
        Batch.TotalTime = (int)Math.Clamp(elapsedMilliseconds, 0L, int.MaxValue);
        Batch.FlowStatus = outcome.Status;
        Batch.Result = outcome.Message;
    }

    internal void WriteOutcome()
    {
        using var db = OpenDatabase();
        var status = Batch.FlowStatus;
        int duration = Batch.TotalTime;
        string? outcome = Batch.Result;
        int updated = DatabaseCommandTiming.Execute(db, "ARVR.FinalizeBatch",
            () => db.Updateable<MeasureBatchModel>()
                .SetColumns(batch => new MeasureBatchModel { FlowStatus = status, TotalTime = duration, Result = outcome })
                .Where(batch => batch.Id == BatchId && batch.Code == Code).ExecuteCommand(), Code);
        if (updated != 1)
            throw new InvalidOperationException($"找不到可回写的 ARVR 流程批次：{BatchId}。");
    }
}
