using System;
using FlowEngineLib.Base;

namespace FlowEngineLib;

public class FlowEngineEventArgs : EventArgs
{
	public string StartNodeName { get; set; }

	public string SerialNumber { get; set; }

	public string Message { get; set; }

	public StatusTypeEnum Status { get; set; }

	public long TotalTime { get; set; }

	public string ErrorNodeName { get; set; }

	public string ErrorNodeId { get; set; }

	/// <summary>The process-local identity of the run producing this event, when supplied by the engine.</summary>
	[Newtonsoft.Json.JsonIgnore]
	[System.Text.Json.Serialization.JsonIgnore]
	public Guid ExecutionId { get; internal init; }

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
