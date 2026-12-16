using System;
using FlowEngineLib.Base;

namespace FlowEngineLib;

public sealed class FlowEngineEventArgs : EventArgs
{
	public string StartNodeName { get; }

	public string SerialNumber { get; }

	public string Message { get; }

	public StatusTypeEnum Status { get; }

	public long TotalTime { get; }

	public string ErrorNodeName { get; }

	public string ErrorNodeId { get; }

	/// <summary>The process-local identity of the run producing this event, when supplied by the engine.</summary>
	[Newtonsoft.Json.JsonIgnore]
	[System.Text.Json.Serialization.JsonIgnore]
	public Guid ExecutionId { get; internal init; }

	/// <summary>The caller's execution deadline elapsed, independently of any node timeout.</summary>
	[Newtonsoft.Json.JsonIgnore]
	[System.Text.Json.Serialization.JsonIgnore]
	public bool IsExecutionTimeout { get; internal init; }

	public FlowEngineEventArgs(
		string startNodeName,
		string serialNumber,
		StatusTypeEnum status,
		long totalTime,
		string message,
		string errorNodeName = "",
		string errorNodeId = "")
	{
		StartNodeName = startNodeName;
		SerialNumber = serialNumber;
		Status = status;
		TotalTime = totalTime;
		Message = message;
		ErrorNodeName = errorNodeName;
		ErrorNodeId = errorNodeId;
	}
}
