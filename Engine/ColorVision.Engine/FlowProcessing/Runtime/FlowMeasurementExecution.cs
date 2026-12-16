using ColorVision.Common.Utilities;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.Services.RC;
using FlowEngineLib;
using FlowEngineLib.Base;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Engine.FlowProcessing;

public static class FlowMeasurementExecution
{
    /// <summary>Binds the caller's persisted batch before the first node can publish a result.</summary>
    public static async Task<FlowEngineRun> StartMeasurementAsync(this FlowEngineControl engine,
        string startNodeName, string serialNumber, MeasureBatchModel? batch = null,
        TimeSpan? executionTimeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        string serial = Tool.SanitizeFileName(serialNumber);
        FlowMeasurementBatch? receipt = batch?.FlowStartReceipt;
        Guid executionId = Guid.Empty;
        try
        {
            FlowEngineRun run = await engine.StartAsync(startNodeName, serial, executionTimeout, cancellationToken,
                Initialize, static () => MqttRCService.GetInstance().ServiceTokens).ConfigureAwait(false);
            if (run.Started)
                return run with { Completion = ObserveCompletionAsync(run.Completion) };

            FlowEngineEventArgs rejection = await run.Completion.ConfigureAwait(false);
            FlowRuntimeActivityRegistry.MarkCompleted(executionId, FlowControlData.MapStatus(rejection.Status), 0);
            if (rejection.Status != StatusTypeEnum.Failed)
                return run;

            string message = engine.IsRunning
                ? EngineLocalization.Format($"未能从“{startNodeName}”启动流程：已有流程正在运行，请等待完成或停止后重试。")
                : EngineLocalization.Format($"未能从“{startNodeName}”启动流程。请检查该起点是否已连接后续节点、流程是否仍在运行，以及设备或服务连接是否就绪。");
            return new FlowEngineRun(false, Task.FromResult(new FlowEngineEventArgs(startNodeName, serial, rejection.Status, 0, message)));
        }
        catch
        {
            FlowRuntimeActivityRegistry.MarkCompleted(executionId, FlowStatus.Failed, 0);
            throw;
        }

        void Initialize(FlowRuntimeResources resources)
        {
            if (batch != null && engine.PersistResults)
            {
                if (receipt == null || !receipt.MatchesPersistedBatch(batch, serial))
                    throw new InvalidOperationException("流程批次与本次启动不匹配，或批次已在数据库维护后失效。");
                receipt.Bind(resources);
            }
            executionId = resources.ExecutionId;
            FlowRuntimeActivityRegistry.MarkStarted(executionId);
        }

        async Task<FlowEngineEventArgs> ObserveCompletionAsync(Task<FlowEngineEventArgs> completion)
        {
            FlowEngineEventArgs result;
            try
            {
                result = await completion.ConfigureAwait(false);
            }
            catch
            {
                FlowRuntimeActivityRegistry.MarkCompleted(executionId, FlowStatus.Failed, 0);
                throw;
            }
            FlowRuntimeActivityRegistry.MarkCompleted(executionId, FlowControlData.MapStatus(result.Status), result.TotalTime);
            FlowPerformanceSampler.QueueIfDue(result.SerialNumber, null, null, result.StartNodeName);
            return result;
        }
    }
}
