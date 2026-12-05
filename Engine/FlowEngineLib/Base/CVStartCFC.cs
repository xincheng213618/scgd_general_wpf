using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FlowEngineLib.Start;
using log4net;
using Newtonsoft.Json;

namespace FlowEngineLib.Base;

public class CVStartCFC : CVBaseCFC
{
	private static readonly ILog logger = LogManager.GetLogger(typeof(CVStartCFC));

    [JsonIgnore] internal Repeat.FlowRepeatRegionRun RepeatRun { get; set; }
    [JsonIgnore] internal int RepeatRound { get; set; }
    [JsonIgnore]
    public bool PersistResults { get; set; } = true;
	internal bool WasDispatched { get; set; }

	private sealed class FlowFinishState
	{
		public readonly object Lock = new object();

		public volatile bool IsFinished;

		public StatusTypeEnum? Status;

		public int FinishedNotificationDeferralCount;

		public CVStartCFC PendingFinishedAction;

		public TaskCompletionSource<FlowStartEventArgs> TrackedCompletion;
		public FlowStartEventArgs TrackedTerminalResult;
	}

	private sealed class FinishedNotificationDeferral : IDisposable
	{
		private CVStartCFC owner;

		public FinishedNotificationDeferral(CVStartCFC owner)
		{
			this.owner = owner;
		}

		public void Dispose()
		{
			CVStartCFC currentOwner = System.Threading.Interlocked.Exchange(ref owner, null);
			currentOwner?.ReleaseFinishedNotification();
		}
	}

	[JsonIgnore]
	private BaseStartNode StartNode;

	[JsonIgnore]
	private readonly FlowFinishState finishState;

	[JsonIgnore]
	public StatusTypeEnum? FinishedStatus
	{
		get { lock (finishState.Lock) return finishState.Status; }
	}

	internal void TrackCompletion() => finishState.TrackedCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
	[JsonIgnore]
	public bool HasFinished => finishState.IsFinished;
	internal TaskCompletionSource<FlowStartEventArgs> TrackedCompletion => finishState.TrackedCompletion;
	internal FlowStartEventArgs TrackedTerminalResult
	{
		get { lock (finishState.Lock) return finishState.TrackedTerminalResult; }
	}

	[JsonIgnore]
	public FlowRuntimeResources RuntimeResources { get; private set; }

	public CVStartCFC()
		: this("")
	{
	}

	public CVStartCFC(StatusTypeEnum statusType, Dictionary<string, object> data)
		: base(statusType, data)
	{
		finishState = new FlowFinishState();
		RuntimeResources = new FlowRuntimeResources();
	}

	public CVStartCFC(CVStartCFC startCFC)
		: base(startCFC.FlowStatus, startCFC.Data)
	{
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
		IsDel = startCFC.IsDel;
		TTL = startCFC.TTL;
		SetActionType(startCFC.GetActionType());
		FlowStatus = startCFC.FlowStatus;
	}

	public CVStartCFC(string sn)
		: this(ActionTypeEnum.Start, sn)
	{
	}

	public CVStartCFC(ActionTypeEnum actionType, string sn)
		: this(null, actionType, sn)
	{
	}

	public CVStartCFC(BaseStartNode startNode, ActionTypeEnum actionType, string sn)
		: base(sn, actionType)
	{
		finishState = new FlowFinishState();
		RuntimeResources = new FlowRuntimeResources();
		StartNode = startNode;
	}

	public void DoFinishing()
	{
		lock (finishState.Lock)
		{
			if (finishState.IsFinished)
			{
				return;
			}
			finishState.IsFinished = true;
			DoFinishingCore();
		}
	}

	public bool TryDoFinishing()
	{
		lock (finishState.Lock)
		{
			if (finishState.IsFinished)
			{
				return false;
			}
			finishState.IsFinished = true;
			DoFinishingCore();
			return true;
		}
	}

	private void DoFinishingCore(bool completeTrackedRun = false)
	{
		IsDel = true;
		EndTime = DateTime.Now;
		NormalizeStopStatus();
		if (FlowStatus == StatusTypeEnum.Runing)
		{
			FlowStatus = StatusTypeEnum.Completed;
		}
		finishState.Status = FlowStatus;
		try
		{
			StartNode?.DoFinishing(this);
		}
		finally
		{
			try { RuntimeResources.Dispose(); }
			catch (Exception error)
			{
				logger.Error($"Failed to release runtime resources for flow {SerialNumber}.", error);
			}
			if (finishState.TrackedCompletion is { } completion)
			{
				FlowStartEventArgs result = BaseStartNode.CreateFinishedEventArgs(this);
				finishState.TrackedTerminalResult = result;
				if (completeTrackedRun)
					completion.TrySetResult(result);
			}
		}
	}

	internal bool TryDoFinishing(Action prepareFinishing, bool completeTrackedRun = false)
	{
		ArgumentNullException.ThrowIfNull(prepareFinishing);
		lock (finishState.Lock)
		{
			if (finishState.IsFinished)
			{
				return false;
			}
			prepareFinishing();
			finishState.IsFinished = true;
			DoFinishingCore(completeTrackedRun);
			return true;
		}
	}

	public BaseStartNode GetStartNode()
	{
		return StartNode;
	}

	public void SetStartNode(BaseStartNode startNode)
	{
		StartNode = startNode;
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

	public void FireFinished()
	{
		BaseStartNode startNode;
		lock (finishState.Lock)
		{
			if (finishState.FinishedNotificationDeferralCount > 0)
			{
				finishState.PendingFinishedAction = this;
				return;
			}
			startNode = StartNode;
		}
		startNode?.FireFinished(this);
	}

	/// <summary>
	/// Defers the flow-completed notification until the current node has
	/// published its terminal notification.
	/// </summary>
	public IDisposable DeferFlowCompletionNotification()
	{
		lock (finishState.Lock)
			finishState.FinishedNotificationDeferralCount++;
		return new FinishedNotificationDeferral(this);
	}

	private void ReleaseFinishedNotification()
	{
		CVStartCFC finishedAction = null;
		lock (finishState.Lock)
		{
			if (finishState.FinishedNotificationDeferralCount <= 0)
				return;

			finishState.FinishedNotificationDeferralCount--;
			if (finishState.FinishedNotificationDeferralCount == 0
				&& finishState.PendingFinishedAction != null)
			{
				finishedAction = finishState.PendingFinishedAction;
				finishState.PendingFinishedAction = null;
			}
		}
		finishedAction?.StartNode?.FireFinished(finishedAction);
	}
}
