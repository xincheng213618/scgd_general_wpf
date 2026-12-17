using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FlowEngineLib.Start;
using log4net;
using Newtonsoft.Json;

namespace FlowEngineLib.Base;

public sealed class CVStartCFC
{
	private static readonly ILog logger = LogManager.GetLogger(typeof(CVStartCFC));

	public DateTime StartTime;
	public DateTime EndTime;
	public long Id;
	public string SerialNumber;
	public int TTL;
	public Dictionary<string, object> Data;

	internal ActionTypeEnum ActionType { get; private set; }

	[JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
	public FlowStatus FlowStatus;

	[JsonIgnore] public bool IsPaused => FlowStatus == FlowStatus.Paused;
	[JsonIgnore] public bool IsRunning => FlowStatus == FlowStatus.Runing;

	[JsonIgnore] internal Repeat.FlowRepeatRegionRun RepeatRun { get; set; }
	[JsonIgnore] internal int RepeatRound { get; set; }
	[JsonIgnore]
	public bool PersistResults { get; set; } = true;

	// Shared by every branch and repeat round of one execution.
	private sealed class FlowFinishState
	{
		public readonly TaskCompletionSource<FlowRunResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public volatile FlowRunResult Result;
		public string StartNodeName;
		// Cleanup owns the first hold. A node can also hold completion until its terminal callback finishes.
		public int Holds = 1;

		public void Release(bool teardown = false)
		{
			lock (this)
			{
				if (--Holds == 0 || teardown)
					Completion.TrySetResult(Result);
			}
		}
	}

	private sealed class CompletionDeferral : IDisposable
	{
		private FlowFinishState state;

		public CompletionDeferral(FlowFinishState state) => this.state = state;

		public void Dispose() => System.Threading.Interlocked.Exchange(ref state, null)?.Release();
	}

	[JsonIgnore]
	internal BaseStartNode StartNode { get; private set; }

	[JsonIgnore]
	private readonly FlowFinishState finishState;

	[JsonIgnore]
	public FlowStatus? FinishedStatus => TerminalResult?.Status;

	[JsonProperty("IsDel")]
	public bool HasFinished => finishState.Result != null;

	[JsonIgnore] public bool IsRetired => HasFinished || RuntimeResources.IsDisposed;

	/// <summary>Also reject late local results while another branch is still releasing resources.</summary>
	[JsonIgnore] public bool ShouldStop => IsRetired || TryGetStopStatus(out _);

	internal Task<FlowRunResult> Completion => finishState.Completion.Task;

	internal FlowRunResult TerminalResult
	{
		get { lock (finishState) return finishState.Result; }
	}

	[JsonIgnore]
	public FlowRuntimeResources RuntimeResources { get; }

	public CVStartCFC()
		: this("")
	{
	}

	public CVStartCFC(CVStartCFC startCFC)
	{
		FlowStatus = startCFC.FlowStatus;
		Data = new Dictionary<string, object>(startCFC.Data);
		StartNode = startCFC.StartNode;
		PersistResults = startCFC.PersistResults;
		finishState = startCFC.finishState;
		RuntimeResources = startCFC.RuntimeResources;
		RepeatRun = startCFC.RepeatRun;
		RepeatRound = startCFC.RepeatRound;
		StartTime = startCFC.StartTime;
		EndTime = startCFC.EndTime;
		Id = startCFC.Id;
		SerialNumber = startCFC.SerialNumber;
		TTL = startCFC.TTL;
		ActionType = startCFC.ActionType;
	}

	public CVStartCFC(string sn)
		: this(null, ActionTypeEnum.Start, sn)
	{
	}

	public CVStartCFC(BaseStartNode startNode, ActionTypeEnum actionType, string sn)
	{
		StartTime = DateTime.Now;
		Id = StartTime.Ticks;
		SerialNumber = sn;
		Data = new Dictionary<string, object>();
		SetActionType(actionType);
		finishState = new FlowFinishState();
		RuntimeResources = new FlowRuntimeResources();
		SetStartNode(startNode);
	}

	/// <summary>Commit the first terminal branch, clean up once, then release this run's waiters.</summary>
	internal bool TryFinish(Action prepareFinishing = null, bool timedOut = false, bool teardown = false)
	{
		lock (finishState)
		{
			if (HasFinished)
				return false;

			prepareFinishing?.Invoke();
			NormalizeStopStatus();
			// A pause can travel through a pass-through branch all the way to End.
			if (FlowStatus is FlowStatus.Paused or FlowStatus.Ready)
				return false;

			EndTime = DateTime.Now;
			if (FlowStatus == FlowStatus.Runing)
				FlowStatus = FlowStatus.Completed;

			finishState.Result = CreateResult(timedOut);
			try
			{
				StartNode?.DoFinishing(this);
			}
			catch (Exception error) when (!teardown)
			{
				logger.Error($"Failed to publish terminal status or clean up flow {SerialNumber}.", error);
			}
			finally
			{
				try { RuntimeResources.Dispose(); }
				catch (Exception error) { logger.Error($"Failed to release runtime resources for flow {SerialNumber}.", error); }
				finishState.Release(teardown);
			}
			return true;
		}
	}

	private FlowRunResult CreateResult(bool timedOut)
	{
		FlowStatus flowStatus = timedOut ? FlowStatus.OverTime : FlowStatus;
		string message = flowStatus == FlowStatus.Canceled ? "Flow execution was canceled." : string.Empty;
		string errorNodeName = string.Empty;
		string errorNodeId = string.Empty;
		if (timedOut)
			message = "Flow execution timed out.";
		else if (flowStatus is FlowStatus.Failed or FlowStatus.OverTime)
		{
			errorNodeName = GetDataString("ErrorNodeName");
			errorNodeId = GetDataString("ErrorNodeId");
			message = GetDataString("Msg");
			if (string.IsNullOrWhiteSpace(message) && !string.IsNullOrWhiteSpace(errorNodeName))
			{
				message = GetDataString(errorNodeName);
			}
			if (string.IsNullOrWhiteSpace(message))
			{
				message = flowStatus.ToString();
			}
		}
		else if (!string.IsNullOrWhiteSpace(GetDataString("TerminationNodeId")))
		{
			string reason = GetDataString("TerminationReason");
			if (!string.IsNullOrWhiteSpace(reason))
				message = reason;
		}
		long totalTime = (long)GetTotalTime().TotalMilliseconds;
		return new FlowRunResult(finishState.StartNodeName ?? string.Empty, SerialNumber, flowStatus, totalTime, message, errorNodeName, errorNodeId)
		{
			ExecutionId = RuntimeResources.ExecutionId,
			IsExecutionTimeout = timedOut
		};
	}

	internal void SetStartNode(BaseStartNode startNode)
	{
		StartNode = startNode;
		finishState.StartNodeName ??= startNode?.NodeName;
	}

	public bool IsSameFlow(CVStartCFC other)
	{
		return other != null && string.Equals(SerialNumber, other.SerialNumber, StringComparison.Ordinal);
	}

	/// <summary>Pairs branch inputs from the same execution and, inside a repeat region, the same round.</summary>
	public bool IsSameExecutionIteration(CVStartCFC other)
	{
		return IsSameFlow(other) && ReferenceEquals(RuntimeResources, other.RuntimeResources)
			&& ReferenceEquals(RepeatRun, other.RepeatRun) && (RepeatRun == null || RepeatRound == other.RepeatRound);
	}

	// LoopNode and the legacy SMU sweep issue a fresh marker on every visit, including nested loops.
	internal long GetLoopVisitId()
	{
		long latest = 0;
		foreach (object value in Data.Values)
			if (value is LoopDataInfo visit && visit.VisitId > latest) latest = visit.VisitId;
		return latest;
	}

	/// <summary>Owns a node-created resource and releases intermediate repeat resources between rounds.</summary>
	public void SetRuntimeResource(string key, object value)
	{
		bool existed = RuntimeResources.TryGet<object>(key, out _);
		RuntimeResources.Set(key, value);
		if (!existed) RepeatRun?.TrackResource(key, RepeatRound);
	}

	public string BuildStatusMsg(string serverCode, string deviceCode, int zIdx)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>(Data.Count + 1);
		dictionary.Add("TTL", TTL);
		foreach (KeyValuePair<string, object> datum in Data)
		{
			dictionary.Add(datum.Key, datum.Value);
		}
		return JsonConvert.SerializeObject(new CVMQTTRequest(serverCode, deviceCode, FlowStatus.ToString(), SerialNumber, dictionary, string.Empty, zIdx), Formatting.None);
	}

	public TimeSpan GetTotalTime()
	{
		return EndTime - StartTime;
	}

	public string ToShortString()
	{
		return SerialNumber + "/" + FlowStatus.ToString() + "/" + StartTime.ToString("O");
	}

	/// <summary>Publish the last node's diagnostics before completing the flow.</summary>
	public IDisposable DeferFlowCompletionNotification()
	{
		lock (finishState)
			finishState.Holds++;
		return new CompletionDeferral(finishState);
	}

	public bool TryGetStopStatus(out FlowStatus status)
	{
		status = FlowStatus;
		if (status is FlowStatus.Failed or FlowStatus.Canceled or FlowStatus.OverTime)
			return true;

		// Some service nodes report a terminal state only in the error node's data.
		var key = GetDataString("ErrorNodeName");
		if (string.IsNullOrWhiteSpace(key))
			return false;

		var text = GetDataString(key);
		if (string.Equals(text, nameof(FlowStatus.Canceled), StringComparison.OrdinalIgnoreCase))
			status = FlowStatus.Canceled;
		else if (string.Equals(text, nameof(FlowStatus.OverTime), StringComparison.OrdinalIgnoreCase))
			status = FlowStatus.OverTime;
		else if (string.Equals(text, nameof(FlowStatus.Failed), StringComparison.OrdinalIgnoreCase) || Data.ContainsKey("Msg"))
			status = FlowStatus.Failed;
		else
			return false;
		return true;
	}

	private string GetDataString(string key)
	{
		try
		{
			return Data != null && Data.TryGetValue(key, out object value) ? Convert.ToString(value) ?? string.Empty : string.Empty;
		}
		catch (Exception error)
		{
			// A node's diagnostic value must not prevent run cleanup.
			logger.Warn($"Cannot read flow completion detail '{key}'.", error);
			return string.Empty;
		}
	}

	public void NormalizeStopStatus()
	{
		if (TryGetStopStatus(out FlowStatus statusType))
		{
			FlowStatus = statusType;
		}
	}

	public void Failed(string message, string nodeName, DateTime startTime, string nodeId = "")
	{
		FlowStatus = FlowStatus.Failed;
		string errorNodeName = nodeName ?? string.Empty;
		AddData("Msg", message ?? string.Empty);
		AddData("ErrorNodeName", errorNodeName);
		if (!string.IsNullOrWhiteSpace(nodeId))
		{
			AddData("ErrorNodeId", nodeId);
		}
		if (!string.IsNullOrWhiteSpace(errorNodeName))
		{
			AddResultStatus(errorNodeName, FlowStatus.ToString(), startTime);
		}
		else
		{
			AddTTL(startTime);
		}
	}

	internal void SetActionType(ActionTypeEnum actionType)
	{
		ActionType = actionType;
		FlowStatus = actionType switch
		{
			ActionTypeEnum.Start => FlowStatus.Runing,
			ActionTypeEnum.Pause => FlowStatus.Paused,
			ActionTypeEnum.Stop => FlowStatus.Canceled,
			_ => FlowStatus.Failed
		};
	}

	public void AddTTL(DateTime startTime)
	{
		TTL += (int)(DateTime.Now - startTime).TotalSeconds;
	}

	public void AddResult(string nodeName, CVServerResponse status, DateTime startTime)
	{
		AddResultStatus(nodeName, status.Status.ToString(), startTime);
	}

	public void OverTime(string nodeName, DateTime startTime, string nodeId = "")
	{
		FlowStatus = FlowStatus.OverTime;
		AddResultStatus(nodeName, FlowStatus.ToString(), startTime);
		AddData("ErrorNodeName", nodeName);
		if (!string.IsNullOrWhiteSpace(nodeId))
		{
			AddData("ErrorNodeId", nodeId);
		}
	}

	private void AddResultStatus(string nodeName, string status, DateTime startTime)
	{
		AddTTL(startTime);
		AddData(nodeName, status);
	}

	private void AddData(string nodeName, object status) => Data[nodeName] = status;

	public bool GetDataValueInt(string key, ref int value)
	{
		if (Data.ContainsKey(key) && Data[key] != null)
		{
			value = Convert.ToInt32(Data[key]);
			return true;
		}
		return false;
	}

	public bool GetDataValueString(string key, ref string value)
	{
		if (Data.ContainsKey(key) && Data[key] != null)
		{
			value = Data[key].ToString();
			return true;
		}
		return false;
	}

	public void MasterValue(string masterValue, int masterId, int masterResultType)
	{
		AddData("MasterValue", masterValue);
		AddData("MasterId", masterId);
		AddData("MasterResultType", masterResultType);
	}
}
