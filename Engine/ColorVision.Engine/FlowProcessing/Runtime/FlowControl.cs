using ColorVision.Common.MVVM;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services.RC;
using FlowEngineLib;
using FlowEngineLib.Base;
using log4net;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.Engine.FlowProcessing
{
    public enum FlowStatus
    {
        Ready,
        Runing,
        Paused,
        Failed,
        Canceled,
        OverTime,
        Completed
    }

    public class FlowControlData : ViewModelBase
    {
        public string Version { get => _Version; set { _Version = value; OnPropertyChanged(); } }
        private string _Version;
        public string ServiceName { get => _ServiceName; set { _ServiceName = value; OnPropertyChanged(); } }
        private string _ServiceName;

        public string EventName { get => _EventName; set { _EventName = value; OnPropertyChanged(); } }
        private string _EventName;

        public int ServiceID { get => _ServiceID; set { _ServiceID = value; OnPropertyChanged(); } }
        private int _ServiceID;

        public string SerialNumber { get => _SerialNumber; set { _SerialNumber = value; OnPropertyChanged(); } }
        private string _SerialNumber;

        public string StartNodeName { get; set; }
        public string ErrorNodeName { get; set; }
        public string ErrorNodeId { get; set; }
        public string Message { get; set; }
        internal Guid ExecutionId { get; init; }

        public StatusTypeEnum Status { get; set; }

        public long TotalTime { get; set; }

        public string Params { get => _Params; set { _Params = value; OnPropertyChanged(); } }
        private string _Params;


        public FlowStatus FlowStatus
        {
            get => Status switch
            {
                StatusTypeEnum.Runing => FlowStatus.Runing,
                StatusTypeEnum.Failed => FlowStatus.Failed,
                StatusTypeEnum.Completed => FlowStatus.Completed,
                StatusTypeEnum.Canceled => FlowStatus.Canceled,
                StatusTypeEnum.OverTime => FlowStatus.OverTime,
                StatusTypeEnum.Paused => FlowStatus.Paused,

                _ => FlowStatus.Ready,
            };
        }
    }
    


    public class FlowControl : ViewModelBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(FlowControl));
        private static readonly TimeSpan StartReadyTimeout = TimeSpan.FromSeconds(5);
        private FlowEngineControl flowEngine;
        public bool PersistResults { get; set; } = true;
        private readonly Func<List<MQTTServiceInfo>> serviceTokensProvider;
        private readonly object lifecycleLock = new object();
        private readonly Dispatcher? uiDispatcher;
        public event EventHandler<FlowControlData> FlowCompleted;

        public string? SerialNumber { get; set; }
        private string? activeStartNodeName;
        private Guid activeExecutionId;
        private TaskCompletionSource<FlowControlData>? activeCompletion;
        private bool isStopping;

        public FlowControl(MQTTControl mQTTControl)
        {
            serviceTokensProvider = () => MqttRCService.GetInstance().ServiceTokens;
            Dispatcher? applicationDispatcher = Application.Current?.Dispatcher;
            uiDispatcher = applicationDispatcher?.CheckAccess() == true
                ? applicationDispatcher
                : null;
        }

        public FlowControl(MQTTControl mQTTControl, FlowEngineControl flowEngine) : this(mQTTControl)
        {
            this.flowEngine = flowEngine;
        }

        internal FlowControl(
            MQTTControl mQTTControl,
            FlowEngineControl flowEngine,
            Func<List<MQTTServiceInfo>> serviceTokensProvider)
            : this(mQTTControl, flowEngine)
        {
            this.serviceTokensProvider = serviceTokensProvider
                ?? throw new ArgumentNullException(nameof(serviceTokensProvider));
        }

        private int _isFlowRun;

        public bool IsFlowRun
        {
            get => Volatile.Read(ref _isFlowRun) != 0;
            set
            {
                int nextValue = value ? 1 : 0;
                if (Interlocked.Exchange(ref _isFlowRun, nextValue) == nextValue)
                    return;

                if (uiDispatcher == null)
                    OnPropertyChanged();
                else
                    uiDispatcher.BeginInvoke(() => OnPropertyChanged());
            }
        }
        public void Stop() => Stop(expectedCompletion: null);

        internal Guid Stop(TaskCompletionSource<FlowControlData>? expectedCompletion)
        {
            string? serialNumber;
            string? startNodeName;
            Guid executionId;
            lock (lifecycleLock)
            {
                if (isStopping || (expectedCompletion != null && !ReferenceEquals(activeCompletion, expectedCompletion)))
                {
                    return Guid.Empty;
                }

                serialNumber = SerialNumber;
                startNodeName = activeStartNodeName;
                executionId = activeExecutionId;
                ClearActiveExecution();
                isStopping = true;
            }
            try
            {
                if (string.IsNullOrWhiteSpace(serialNumber))
                    return Guid.Empty;

                if (string.IsNullOrWhiteSpace(startNodeName))
                    flowEngine.StopNode(serialNumber);
                else
                    flowEngine.StopNode(startNodeName, serialNumber);
            }
            finally
            {
                lock (lifecycleLock)
                {
                    if (!string.IsNullOrWhiteSpace(serialNumber))
                        FlowRuntimeActivityRegistry.MarkCompleted(this, executionId, FlowStatus.Canceled, 0);
                    isStopping = false;
                    IsFlowRun = false;
                }
            }
            return executionId;
        }

        public async Task<bool> TryStartAsync(string sn, CancellationToken cancellationToken = default) =>
            await TryStartCoreAsync(flowEngine.GetStartNodeName(), sn, null, cancellationToken);

        public Task<bool> TryStartAsync(string startNodeName, string sn, CancellationToken cancellationToken = default) =>
            TryStartCoreAsync(startNodeName, sn, null, cancellationToken);

        internal Task<bool> TryStartExecutionAsync(string startNodeName, string sn, FlowMeasurementBatch? batch,
            TaskCompletionSource<FlowControlData> completion, CancellationToken cancellationToken) =>
            TryStartCoreAsync(startNodeName, sn, batch == null ? null : batch.Bind, cancellationToken, completion);

        /// <summary>Starts a flow whose measurement batch has already been persisted by the caller.</summary>
        public Task<bool> TryStartWithBatchAsync(string sn, int batchId, string connectionString, long batchInsertStartedAt, CancellationToken cancellationToken = default)
        {
            string serialNumber = ColorVision.Common.Utilities.Tool.SanitizeFileName(sn);
            FlowMeasurementBatch? batch = PersistResults && batchId > 0
                ? FlowMeasurementBatch.CapturePersisted(serialNumber, batchId, connectionString, batchInsertStartedAt)
                : null;
            Action<FlowRuntimeResources>? initializeRuntimeResources = batch == null ? null : batch.Bind;
            return TryStartCoreAsync(flowEngine.GetStartNodeName(), serialNumber, initializeRuntimeResources, cancellationToken);
        }

        /// <summary>Starts a flow using the database identity captured by <see cref="BatchResultMasterDao.InsertForFlow"/>.</summary>
        public Task<bool> TryStartWithBatchAsync(string sn, MeasureBatchModel batch, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(batch);
            string serialNumber = ColorVision.Common.Utilities.Tool.SanitizeFileName(sn);
            FlowMeasurementBatch? receipt = batch.FlowStartReceipt;
            return TryStartCoreAsync(flowEngine.GetStartNodeName(), serialNumber, BindReceipt, cancellationToken);

            void BindReceipt(FlowRuntimeResources resources)
            {
                if (receipt == null || !receipt.MatchesPersistedBatch(batch, serialNumber))
                    throw new InvalidOperationException("流程批次与本次启动不匹配，或批次已在数据库维护后失效。");
                receipt.Bind(resources);
            }
        }

        private async Task<bool> TryStartCoreAsync(string startNodeName, string sn, Action<FlowRuntimeResources>? initializeRuntimeResources,
            CancellationToken cancellationToken, TaskCompletionSource<FlowControlData>? completion = null)
        {
            if (string.IsNullOrWhiteSpace(startNodeName))
                return false;

            bool readyBefore = flowEngine.IsStartNodeReady(startNodeName);
            bool readinessSucceeded = false;
            bool started = false;
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                readinessSucceeded = await flowEngine.EnsureStartNodeReadyAsync(startNodeName, StartReadyTimeout, cancellationToken);
                if (readinessSucceeded)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    started = TryStart(startNodeName, sn, initializeRuntimeResources, completion);
                }
                return started;
            }
            finally
            {
                stopwatch.Stop();
                log.InfoFormat(
                    "流程启动准备[{0}] => StartNode={1}, ReadyBefore={2}, ReadinessSucceeded={3}, Started={4}, Elapsed={5}ms",
                    sn,
                    startNodeName,
                    readyBefore,
                    readinessSucceeded,
                    started,
                    stopwatch.ElapsedMilliseconds);
            }
        }

        internal static string DescribeRemoteDependency(string startNodeName, CVBaseServerNode remote) =>
            $"{startNodeName} → {remote.Title} (Service={remote.NodeType}/{remote.NodeName}, DeviceCode={remote.DeviceCode})";

        private bool TryStart(string startNodeName, string sn, Action<FlowRuntimeResources>? initializeRuntimeResources,
            TaskCompletionSource<FlowControlData>? completion)
        {
            sn = ColorVision.Common.Utilities.Tool.SanitizeFileName(sn);
            lock (lifecycleLock)
            {
                if (IsFlowRun || isStopping)
                    return false;
                if (!flowEngine.CanStartNode(startNodeName))
                    return false;

                // Service lookup can fail before the engine has a run to stop.
                List<MQTTServiceInfo>? serviceTokens = flowEngine.FindRemoteServiceNode(startNodeName) != null ? serviceTokensProvider() : null;
                IsFlowRun = true;
                SerialNumber = sn;
                activeStartNodeName = startNodeName;
                activeCompletion = completion;

                flowEngine.Finished -= FinishedAsync;
                flowEngine.Finished += FinishedAsync;
                FlowRuntimeActivityRegistry.MarkStarted(this);
                try
                {
                    bool persistResults = PersistResults;
                    flowEngine.PersistResults = persistResults;
                    if (!flowEngine.TryStartNode(startNodeName, sn, serviceTokens, resources =>
                    {
                        // A downstream node can finish during the first dispatch.
                        activeExecutionId = resources.ExecutionId;
                        if (persistResults)
                            initializeRuntimeResources?.Invoke(resources);
                    }))
                    {
                        FlowRuntimeActivityRegistry.MarkCompleted(this, activeExecutionId, FlowStatus.Failed, 0);
                        ClearActiveExecution();
                        IsFlowRun = false;
                        return false;
                    }
                    return true;
                }
                catch
                {
                    FlowRuntimeActivityRegistry.MarkCompleted(this, activeExecutionId, FlowStatus.Failed, 0);
                    ClearActiveExecution();
                    IsFlowRun = false;
                    throw;
                }
            }
        }

        private void ClearActiveExecution()
        {
            flowEngine.Finished -= FinishedAsync;
            SerialNumber = null;
            activeStartNodeName = null;
            activeExecutionId = Guid.Empty;
            activeCompletion = null;
        }

        public void FinishedAsync(object sender, FlowEngineEventArgs e)
        {
            FlowControlData data;
            EventHandler<FlowControlData>? completedHandlers;
            lock (lifecycleLock)
            {
                if (isStopping || !string.Equals(e.SerialNumber, SerialNumber, StringComparison.Ordinal)
                    || (!string.IsNullOrWhiteSpace(activeStartNodeName)
                        && !string.Equals(e.StartNodeName, activeStartNodeName, StringComparison.Ordinal))
                    || (e.ExecutionId != Guid.Empty && e.ExecutionId != activeExecutionId))
                    return;

                var completion = activeCompletion;
                Guid executionId = activeExecutionId;
                ClearActiveExecution();
                data = new FlowControlData()
                {
                    StartNodeName = e.StartNodeName,
                    ErrorNodeName = e.ErrorNodeName,
                    ErrorNodeId = e.ErrorNodeId,
                    SerialNumber = e.SerialNumber,
                    ExecutionId = executionId,
                    EventName = e.Status.ToString(),
                    Status = e.Status,
                    TotalTime = e.TotalTime,
                    Message = e.Message,
                    Params = e.Message
                };
                completedHandlers = FlowCompleted;
                FlowRuntimeActivityRegistry.MarkCompleted(this, executionId, data.FlowStatus, data.TotalTime);
                IsFlowRun = false;
                completion?.TrySetResult(data);
            }
            Diagnostics.FlowPerformanceSampler.QueueIfDue(data.SerialNumber, null, null, data.StartNodeName);
            try
            {
                if (uiDispatcher == null || uiDispatcher.CheckAccess())
                    PublishFlowCompleted(completedHandlers, data);
                else
                    uiDispatcher.BeginInvoke(() => PublishFlowCompleted(completedHandlers, data));
            }
            catch (Exception ex)
            {
                log.Error("流程完成事件异常", ex);
            }
        }

        private void PublishFlowCompleted(
            EventHandler<FlowControlData>? completedHandlers,
            FlowControlData data)
        {
            if (completedHandlers == null)
                return;

            foreach (Delegate subscriber in completedHandlers.GetInvocationList())
            {
                try
                {
                    ((EventHandler<FlowControlData>)subscriber)(this, data);
                }
                catch (Exception ex)
                {
                    log.Error("流程完成订阅者处理失败", ex);
                }
            }
        }
    }
}
