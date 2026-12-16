using FlowEngineLib;
using FlowEngineLib.Base;
using System;

namespace ColorVision.Engine.FlowProcessing;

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

public sealed record FlowControlData
{
    public static FlowControlData FromEngine(FlowEngineEventArgs result) => new()
    {
        StartNodeName = result.StartNodeName,
        SerialNumber = result.SerialNumber,
        ExecutionId = result.ExecutionId,
        IsExecutionTimeout = result.IsExecutionTimeout,
        Status = result.Status,
        Message = result.Message,
        ErrorNodeName = result.ErrorNodeName,
        ErrorNodeId = result.ErrorNodeId,
        TotalTime = result.TotalTime
    };

    internal static FlowControlData Create(string startNodeName, string serialNumber, StatusTypeEnum status, string message) =>
        FromEngine(new FlowEngineEventArgs(startNodeName, serialNumber, status, 0, message));

    public string SerialNumber { get; init; } = string.Empty;
    public string StartNodeName { get; init; } = string.Empty;
    public string ErrorNodeName { get; init; } = string.Empty;
    public string ErrorNodeId { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    internal Guid ExecutionId { get; init; }
    [Newtonsoft.Json.JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExecutionTimeout { get; init; }
    public StatusTypeEnum Status { get; init; }
    public long TotalTime { get; init; }

    public FlowStatus FlowStatus => MapStatus(Status);

    internal static FlowStatus MapStatus(StatusTypeEnum status) => status switch
    {
        StatusTypeEnum.Runing => FlowStatus.Runing,
        StatusTypeEnum.Failed => FlowStatus.Failed,
        StatusTypeEnum.Completed => FlowStatus.Completed,
        StatusTypeEnum.Canceled => FlowStatus.Canceled,
        StatusTypeEnum.OverTime => FlowStatus.OverTime,
        StatusTypeEnum.Paused => FlowStatus.Paused,
        _ => FlowStatus.Ready
    };
}
