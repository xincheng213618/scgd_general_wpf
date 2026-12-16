using System;
using System.Threading.Tasks;

namespace FlowEngineLib;

// Batch history stores the numbers. Node templates and MQTT messages use the names.
public enum FlowStatus
{
	Ready = 0,
	Runing = 1,
	Paused = 2,
	Failed = 3,
	Canceled = 4,
	OverTime = 5,
	Completed = 6
}

/// <summary>Started reports admission. Completion belongs to this run even if a later run reuses the serial number.</summary>
public sealed record FlowEngineRun(bool Started, Task<FlowRunResult> Completion);

/// <summary>One immutable result for node execution, before any business post-processing.</summary>
public sealed record FlowRunResult(string StartNodeName, string SerialNumber,
	[property: Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))] FlowStatus Status,
	long TotalTime, string Message, string ErrorNodeName = "", string ErrorNodeId = "")
{
	/// <summary>The graph completed successfully. Host processing and product judgments follow this result.</summary>
	[Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
	public bool Succeeded => Status == FlowStatus.Completed;

	[Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
	public Guid ExecutionId { get; internal init; }

	/// <summary>The caller's execution deadline elapsed, independently of any node timeout.</summary>
	[Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
	public bool IsExecutionTimeout { get; internal init; }
}
