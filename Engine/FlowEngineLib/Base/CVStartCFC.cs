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

		public FlowEngineEventArgs TerminalResult;

		public string StartNodeName;

		public bool NotificationRequested;

		public int FinishedNotificationDeferralCount;

		public CVStartCFC PendingFinishedAction;

		public TaskCompletionSource<FlowEngineEventArgs> TrackedCompletion;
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
	public StatusTypeEnum? FinishedStatus => TerminalResult?.Status;

	internal void TrackCompletion() => finishState.TrackedCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
	[JsonIgnore]
	public bool HasFinished => finishState.IsFinished;
	internal TaskCompletionSource<FlowEngineEventArgs> TrackedCompletion => finishState.TrackedCompletion;
	internal FlowEngineEventArgs TerminalResult
	{
		get { lock (finishState.Lock) return finishState.TerminalResult; }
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
		SetStartNode(startNode);
	}

	public void DoFinishing() => TryDoFinishing();

	public bool TryDoFinishing() => TryDoFinishing(null);

	// Node exits publish only after the shared finish lock has been released.
	// Startup rejection and bulk teardown deliberately use TryDoFinishing without notification.
	internal bool TryFinish(Action prepareFinishing = null, bool timedOut = false)
	{
		try
		{
			if (!TryDoFinishing(prepareFinishing, timedOut: timedOut))
				return false;
		}
		catch (Exception error) when (TerminalResult != null)
		{
			// A status publish or downstream cleanup failure must not strand the committed run.
			logger.Error($"Failed to publish terminal status or clean up flow {SerialNumber}.", error);
		}
		FireFinished();
		return true;
	}

	internal bool TryDoFinishing(Action prepareFinishing, bool completeTrackedRun = false, bool timedOut = false)
	{
		lock (finishState.Lock)
		{
			if (finishState.IsFinished)
			{
				return false;
			}
			prepareFinishing?.Invoke();
			finishState.IsFinished = true;
			DoFinishingCore(completeTrackedRun, timedOut);
			return true;
		}
	}

	private void DoFinishingCore(bool completeTrackedRun, bool timedOut)
	{
		IsDel = true;
		EndTime = DateTime.Now;
		NormalizeStopStatus();
		if (FlowStatus == StatusTypeEnum.Runing)
		{
			FlowStatus = StatusTypeEnum.Completed;
		}
		// Freeze the finishing branch's result before cleanup or deferred callbacks can change its data.
		finishState.TerminalResult = BaseStartNode.CreateFinishedEventArgs(this, finishState.StartNodeName, timedOut);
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
			if (completeTrackedRun)
				finishState.TrackedCompletion?.TrySetResult(finishState.TerminalResult);
		}
	}

	public BaseStartNode GetStartNode()
	{
		return StartNode;
	}

	public void SetStartNode(BaseStartNode startNode)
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
			if (finishState.NotificationRequested) return;
			finishState.NotificationRequested = true;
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
