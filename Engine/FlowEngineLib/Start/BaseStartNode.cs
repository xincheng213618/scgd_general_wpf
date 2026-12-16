using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using FlowEngineLib.Base;
using FlowEngineLib.MQTT;
using log4net;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Start;

public abstract class BaseStartNode : CVTerminalNode, IDisposable
{
	protected override STNodeEndCap EndCap => STNodeEndCap.Left;

	private static readonly ILog logger = LogManager.GetLogger(typeof(BaseStartNode));

	public STNodeOption m_op_start;

	protected STNodeOption[] m_op_loop;

	protected Dictionary<string, CVStartCFC> startActions;

	private readonly object startActionsLock = new object();

	private int stopAllDepth;

	protected Dictionary<string, List<CVBaseServerNode>> topicServer;

	protected Dictionary<string, List<CVServiceProxy>> topicServerProxy;

	private readonly object topicSubscriptionsLock = new object();

	private int topicSubscriptionVersion;

	protected int LoopNum = 2;

	private bool ready;

	public bool Ready
	{
		get => Volatile.Read(ref ready);
		set => Volatile.Write(ref ready, value);
	}

	public virtual bool RequiresConnectionReady => false;

	[Newtonsoft.Json.JsonIgnore]
	public bool PersistResults { get; set; } = true;

	public virtual bool IsExecutionReady => !RequiresConnectionReady || Ready;

	internal Func<string> ExecutionBlockReasonProvider { get; set; }

	public bool CanAcceptStart => m_op_start != null && m_op_start.ConnectionCount > 0
		&& ExecutionBlockReasonProvider?.Invoke() == null;

	protected int TopicSubscriptionVersion => Volatile.Read(ref topicSubscriptionVersion);

	public bool Running
	{
		get => running;
		set => running = value;
	}

	private volatile bool running;

	public event FlowEngineEventHandler Finished;

	protected BaseStartNode(string title, int loopNum = 2)
		: base(title, "StartNode", "S1")
	{
		LoopNum = loopNum;
		topicServer = new Dictionary<string, List<CVBaseServerNode>>();
		topicServerProxy = new Dictionary<string, List<CVServiceProxy>>();
		startActions = new Dictionary<string, CVStartCFC>();
		Ready = false;
		Running = false;
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		m_op_start = new STNodeOption("OUT_START", typeof(CVStartCFC), bSingle: false);
		base.OutputOptions.Add(m_op_start);
		m_op_loop = new STNodeOption[LoopNum];
		// Legacy flows address each slot separately. They share one port on the canvas.
		for (int i = 0; i < LoopNum; i++)
		{
			m_op_loop[i] = new STNodeOption($"OUT_LOOP{i + 1}", typeof(CVLoopCFC), bSingle: false)
			{
				DisplayAnchor = i == 0 ? null : m_op_loop[0],
			};
			base.OutputOptions.Add(m_op_loop[i]);
			m_op_loop[i].Connected += m_op_loop_Connected;
			m_op_loop[i].DisConnected += m_op_loop_DisConnected;
		}
		m_op_start.Connected += m_op_start_Connected;
		m_op_start.DisConnected += m_op_start_DisConnected;
	}

	public void DoLoopNextAction(CVLoopCFC next)
	{
		CVStartCFC cFC = GetCFC(next.SerialNumber);
		if (!next.MatchesActiveRun(cFC)) return;
		string msg = cFC.BuildStatusMsg(base.NodeName, base.DeviceCode, -1);
		DoPublishStatus(msg);
		STNodeOption output = FindLoopOutput(next.NodeName);
		if (output != null) DoLoopTransferData(output, next);
	}

	internal LoopDataInfo FindLoopVisit(CVStartCFC action, string nodeName)
	{
		STNodeOption output = FindLoopOutput(nodeName);
		if (output == null) return null;
		STNodeOption[] targets = output.ConnectedOption.Where(input => MatchesLoopTarget(input, nodeName)).Take(2).ToArray();
		if (targets.Length != 1) return null;
		return targets[0].Owner switch
		{
			LoopNode loop => loop.GetLoopVisit(action),
			SMUBaseNode smu => smu.GetLoopVisit(action),
			_ => null,
		};
	}

	private STNodeOption FindLoopOutput(string nodeName) => nodeName == null ? null
		: m_op_loop?.FirstOrDefault(output => output.ConnectedOption.Any(input => MatchesLoopTarget(input, nodeName)));

	private static bool MatchesLoopTarget(STNodeOption input, string nodeName) => input.Owner switch
	{
		LoopNode loop => string.Equals(loop.NodeName, nodeName, StringComparison.Ordinal),
		ICVLoopNextNode loop => string.Equals(loop.LoopName, nodeName, StringComparison.Ordinal),
		_ => false,
	};

	protected void m_op_loop_DisConnected(object sender, STNodeOptionEventArgs e)
	{
		STNodeOption sTNodeOption = sender as STNodeOption;
		SetOptionText(sTNodeOption, "OUT_LOOP" + base.OutputOptions.IndexOf(sTNodeOption));
		DoLoopDisConnected(sTNodeOption, e);
	}

	protected void m_op_loop_Connected(object sender, STNodeOptionEventArgs e)
	{
		STNodeOption sTNodeOption = sender as STNodeOption;
		SetOptionText(sTNodeOption, "--");
		DoLoopConnected(sTNodeOption, e);
	}

	protected virtual void DoLoopDisConnected(STNodeOption op, STNodeOptionEventArgs e)
	{
	}

	protected virtual void DoLoopConnected(STNodeOption sender, STNodeOptionEventArgs e)
	{
	}

	protected virtual void DoStartConnected(STNodeOption sender, STNodeOptionEventArgs e)
	{
	}

	protected virtual void DoStartDisConnected(STNodeOption sender, STNodeOptionEventArgs e)
	{
	}

	protected virtual void DoStatusTransferData(CVStartCFC action)
	{
	}

	private void m_op_start_DisConnected(object sender, STNodeOptionEventArgs e)
	{
		STNodeOption sTNodeOption = sender as STNodeOption;
		SetOptionText(sTNodeOption, "OUT_START");
		DoStartDisConnected(sTNodeOption, e);
	}

	private void m_op_start_Connected(object sender, STNodeOptionEventArgs e)
	{
		STNodeOption sTNodeOption = sender as STNodeOption;
		SetOptionText(sTNodeOption, "--");
		DoStartConnected(sTNodeOption, e);
	}

	public virtual void DoLoopTransferData(STNodeOption sender, CVLoopCFC next)
	{
		if (sender.ConnectionCount > 0)
		{
			SetOptionText(sender, DateTime.Now.ToString("HH:mm:ss:fffff"));
			ThreadPool.QueueUserWorkItem(DoLoopNextTask, new KeyValuePair<STNodeOption, CVLoopCFC>(sender, next));
		}
	}

	private void DoLoopNextTask(object obj)
	{
		KeyValuePair<STNodeOption, CVLoopCFC> keyValuePair = (KeyValuePair<STNodeOption, CVLoopCFC>)obj;
		STNodeOption key = keyValuePair.Key;
		CVLoopCFC value = keyValuePair.Value;
		if (!value.MatchesActiveRun(GetCFC(value.SerialNumber))) return;
		key.TransferData(value);
		DoLoopNextAction(value, value.NodeName);
	}

	protected virtual void DoLoopNextAction(CVLoopCFC next, string nodeName)
	{
	}

	private bool TryStartup(CVStartCFC action, CancellationToken cancellationToken)
	{
		string blockReason = ExecutionBlockReasonProvider?.Invoke();
		if (blockReason != null) { logger.Warn(blockReason); return false; }
		lock (startActionsLock)
		{
			// A stop before registration sees no action. Check under the same lock used by TryStopRun.
			cancellationToken.ThrowIfCancellationRequested();
			if (stopAllDepth > 0 || startActions.Count != 0)
			{
				return false;
			}
			startActions.Add(action.SerialNumber, action);
			action.WasDispatched = true;
			Running = true;
		}
		try
		{
			logger.InfoFormat("Flow Started[{0}/{1}]", m_nodeName, action.SerialNumber);
			Repeat.FlowRepeatRegion.ResetStates(this);
			SetOptionText(m_op_start, action.SerialNumber);
			m_op_start.TransferData(action);
			return true;
		}
		catch
		{
			try
			{
				action.TryDoFinishing(() => action.SetActionType(ActionTypeEnum.Fail));
			}
			catch (Exception error)
			{
				logger.Error($"Failed to clean up flow startup for {action.SerialNumber}.", error);
			}
			throw;
		}
	}

	protected virtual void DoStartTransferData(CVStartCFC action, CancellationToken cancellationToken = default)
	{
		if (action != null)
			action.SerialNumber = ColorVision.Common.Utilities.Tool.SanitizeFileName(action.SerialNumber);
		if (m_op_start.ConnectionCount <= 0 && (action == null || !action.IsStop))
		{
			return;
		}
		if (action != null)
		{
			string serialNumber = action.SerialNumber;
			CVStartCFC cVStartCFC = string.IsNullOrEmpty(serialNumber) ? null : GetCFC(serialNumber);
			if (cVStartCFC == null)
			{
				if (action.IsRunning)
				{
					if (!TryStartup(action, cancellationToken))
					{
						action.SetStatusType(StatusTypeEnum.Failed);
					}
				}
				else
				{
					action.SetStatusType(StatusTypeEnum.Failed);
				}
				DoStatusTransferData(action);
				return;
			}
			if (action.IsStop)
			{
				TryFinishStoppedAction(cVStartCFC, action.GetActionType());
			}
			else if (cVStartCFC.GetActionType() != action.GetActionType())
			{
				cVStartCFC.SetActionType(action.GetActionType());
				SetOptionText(m_op_start, cVStartCFC.SerialNumber);
				m_op_start.TransferData(cVStartCFC);
			}
			DoStatusTransferData(cVStartCFC);
		}
		else
		{
			SetOptionText(m_op_start, "--");
			m_op_start.TransferData(action);
		}
	}

	private bool TryRemoveStartAction(CVStartCFC action)
	{
		string serialNumber = action.SerialNumber;
		bool removed;
		lock (startActionsLock)
		{
			removed = startActions.TryGetValue(serialNumber, out CVStartCFC current)
				&& ReferenceEquals(current.RuntimeResources, action.RuntimeResources)
				&& startActions.Remove(serialNumber);
			if (removed) Running = startActions.Count > 0;
		}
		if (!removed)
		{
			logger.WarnFormat("Ignoring completion for a flow that does not own the start mapping => {0}", action.ToShortString());
			return false;
		}

		TimeSpan totalTime = action.GetTotalTime();
		SetOptionText(m_op_start, $"{totalTime.TotalSeconds:F4}s" + "/--");
		for (int i = 0; i < 2; i++)
		{
			if (m_op_loop[i].ConnectionCount > 0)
			{
				SetOptionText(m_op_loop[i], "--");
			}
		}
		if (logger.IsInfoEnabled)
		{
			logger.InfoFormat("Remove Flow Mapping => {0}", serialNumber);
		}
		m_op_start.TransferData(action);
		return true;
	}

	public virtual void DoFinishing(CVStartCFC startAction)
	{
		if (!TryRemoveStartAction(startAction)) return;
		string msg = startAction.BuildStatusMsg(m_nodeName, m_deviceCode, -1);
		DoPublishStatus(msg);
	}

	public CVStartCFC GetCFC(string serialNumber)
	{
		serialNumber = ColorVision.Common.Utilities.Tool.SanitizeFileName(serialNumber);
		lock (startActionsLock)
		{
			if (startActions.TryGetValue(serialNumber, out CVStartCFC action))
			{
				return action;
			}
		}
		return null;
	}

	public virtual void DoPublishStatus(string msg)
	{
	}

	public virtual void DoPublish(MQActionEvent act)
	{
	}

	// Register cleanup at the original command's admission point. Returning false vetoes that command.
	internal virtual void PublishWithDeferredCleanup(MQActionEvent action, Func<object, Action<MQActionEvent, Func<bool>>, bool> onPublish)
	{
		if (onPublish(this, (cleanup, canPublish) =>
		{
			if (canPublish()) DoPublish(cleanup);
		})) DoPublish(action);
	}

	public virtual void DoSubscribe(string topic, CVBaseServerNode serverNode)
	{
		if (string.IsNullOrWhiteSpace(topic) || serverNode == null)
		{
			return;
		}
		lock (topicSubscriptionsLock)
		{
			if (topicServer.ContainsKey(topic))
			{
				List<CVBaseServerNode> list = topicServer[topic];
				foreach (CVBaseServerNode item in list)
				{
					if (item == serverNode)
					{
						return;
					}
				}
				list.Add(serverNode);
				return;
			}
			List<CVBaseServerNode> list2 = new List<CVBaseServerNode>();
			list2.Add(serverNode);
			topicServer.Add(topic, list2);
			Interlocked.Increment(ref topicSubscriptionVersion);
		}
	}

	public virtual void DoSubscribe(string topic, CVServiceProxy serverNodeProxy)
	{
		if (string.IsNullOrWhiteSpace(topic) || serverNodeProxy == null)
		{
			return;
		}
		lock (topicSubscriptionsLock)
		{
			if (topicServerProxy.ContainsKey(topic))
			{
				List<CVServiceProxy> list = topicServerProxy[topic];
				if (!list.Contains(serverNodeProxy))
				{
					list.Add(serverNodeProxy);
				}
				return;
			}
			List<CVServiceProxy> list2 = new List<CVServiceProxy>();
			list2.Add(serverNodeProxy);
			topicServerProxy.Add(topic, list2);
			Interlocked.Increment(ref topicSubscriptionVersion);
		}
	}

	protected (int Version, string[] Topics) GetTopicSubscriptionsSnapshot()
	{
		lock (topicSubscriptionsLock)
		{
			return (
				topicSubscriptionVersion,
				topicServer.Keys.Concat(topicServerProxy.Keys).Distinct(StringComparer.Ordinal).ToArray());
		}
	}

	protected List<CVBaseServerNode> GetServerSubscribersSnapshot(string topic)
	{
		lock (topicSubscriptionsLock)
		{
			return topicServer.TryGetValue(topic, out List<CVBaseServerNode> subscribers)
				? new List<CVBaseServerNode>(subscribers)
				: null;
		}
	}

	protected List<CVServiceProxy> GetServiceProxySubscribersSnapshot(string topic)
	{
		lock (topicSubscriptionsLock)
		{
			return topicServerProxy.TryGetValue(topic, out List<CVServiceProxy> subscribers)
				? new List<CVServiceProxy>(subscribers)
				: null;
		}
	}

	public virtual Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default)
	{
		return Task.FromResult(IsExecutionReady);
	}

	public void Start(string serialNumber)
	{
		TryStart(serialNumber);
	}

	public bool TryStart(string serialNumber) => TryStartRun(serialNumber, trackCompletion: false) != null;

	internal CVStartCFC TryStartRun(string serialNumber, bool trackCompletion, Action<FlowRuntimeResources> initializeRuntimeResources = null,
		CancellationToken cancellationToken = default)
	{
		serialNumber = ColorVision.Common.Utilities.Tool.SanitizeFileName(serialNumber);
		if (!CanAcceptStart)
		{
			logger.WarnFormat("Flow start rejected because the start node has no connected output => {0}", m_nodeName);
			return null;
		}
		CVStartCFC start = new CVStartCFC(serialNumber) { PersistResults = PersistResults };
		try
		{
			initializeRuntimeResources?.Invoke(start.RuntimeResources);
			if (trackCompletion)
				start.TrackCompletion();
			// The first node can block or finish synchronously, before the engine can await completion.
			using var stopDuringDispatch = cancellationToken.Register(() => TryStopRun(start));
			cancellationToken.ThrowIfCancellationRequested();
			DoDispatch(start, cancellationToken);
			// A downstream node can finish synchronously before dispatch returns.
			return start.WasDispatched ? start : null;
		}
		finally
		{
			if (!start.WasDispatched)
			{
				try { start.RuntimeResources.Dispose(); }
				catch (Exception error) { logger.Error($"Failed to release resources for rejected flow {serialNumber}.", error); }
			}
		}
	}

	protected void DoDispatch(CVStartCFC start, CancellationToken cancellationToken = default)
	{
		if (start.GetActionType() == ActionTypeEnum.Start)
		{
			start.SetStartNode(this);
		}
		DoStartTransferData(start, cancellationToken);
	}

	public void Stop(string serialNumber)
	{
		if (GetCFC(serialNumber) is { } action)
			TryStopRun(action);
	}

	internal void TryStopRun(CVStartCFC action, bool timedOut = false)
	{
		if (!ReferenceEquals(GetCFC(action.SerialNumber), action))
			return;
		// Device cleanup still receives Stop for a local execution deadline.
		if (TryFinishStoppedAction(action, ActionTypeEnum.Stop, timedOut))
			DoStatusTransferData(action);
	}

	private static bool TryFinishStoppedAction(CVStartCFC action, ActionTypeEnum actionType, bool timedOut = false) =>
		action.TryFinish(() => action.SetActionType(actionType), timedOut);

	public void StopAll()
	{
		CVStartCFC[] actions;
		ExceptionDispatchInfo firstFailure = null;
		lock (startActionsLock)
		{
			stopAllDepth++;
			actions = startActions.Values.ToArray();
		}
		try
		{
			foreach (CVStartCFC action in actions)
			{
				try
				{
					// Bulk teardown settles run waiters without publishing a Finished event.
					action.TryDoFinishing(() => action.SetActionType(ActionTypeEnum.Stop), completeTrackedRun: true);
				}
				catch (Exception ex)
				{
					firstFailure ??= ExceptionDispatchInfo.Capture(ex);
				}
			}
		}
		finally
		{
			lock (startActionsLock)
			{
				stopAllDepth--;
				Running = startActions.Count > 0;
			}
		}
		firstFailure?.Throw();
	}

	public virtual void Dispose()
	{
		ExecutionBlockReasonProvider = null;
		lock (topicSubscriptionsLock)
		{
			topicServer.Clear();
			topicServerProxy.Clear();
			Interlocked.Increment(ref topicSubscriptionVersion);
		}
		Ready = false;
		GC.SuppressFinalize(this);
	}

	public void FireFinished(CVStartCFC startAction)
	{
		if (startAction == null)
		{
			logger.WarnFormat("Fire Flow Finished ignored because start action is null");
			return;
		}
		FlowEngineEventHandler finished = Finished;
		if (finished == null && startAction.TrackedCompletion == null)
			return;

		FlowEngineEventArgs result = startAction.TerminalResult ?? CreateFinishedEventArgs(startAction, NodeName);
		foreach (FlowEngineEventHandler handler in finished?.GetInvocationList() ?? Array.Empty<Delegate>())
		{
			try
			{
				handler(this, result);
			}
			catch (Exception error)
			{
				logger.Error($"Start node completion subscriber failed for flow {result.SerialNumber}.", error);
			}
		}
		startAction.TrackedCompletion?.TrySetResult(result);
	}

	internal static FlowEngineEventArgs CreateFinishedEventArgs(CVStartCFC startAction, string startNodeName, bool timedOut = false)
	{
		StatusTypeEnum flowStatus = timedOut ? StatusTypeEnum.OverTime : startAction.FlowStatus;
		string message = flowStatus == StatusTypeEnum.Canceled ? "Flow execution was canceled." : string.Empty;
		string errorNodeName = string.Empty;
		string errorNodeId = string.Empty;
		if (timedOut)
			message = "Flow execution timed out.";
		else if (flowStatus == StatusTypeEnum.Failed || flowStatus == StatusTypeEnum.OverTime)
		{
			Dictionary<string, object> data = startAction.Data;
			errorNodeName = GetDataString(data, "ErrorNodeName");
			errorNodeId = GetDataString(data, "ErrorNodeId");
			message = GetDataString(data, "Msg");
			if (string.IsNullOrWhiteSpace(message) && !string.IsNullOrWhiteSpace(errorNodeName))
			{
				message = GetDataString(data, errorNodeName);
			}
			if (string.IsNullOrWhiteSpace(message))
			{
				message = flowStatus.ToString();
			}
		}
		long totalTime = (long)startAction.GetTotalTime().TotalMilliseconds;
		return new FlowEngineEventArgs(startNodeName, startAction.SerialNumber, flowStatus, totalTime, message, errorNodeName, errorNodeId)
		{
			ExecutionId = startAction.RuntimeResources.ExecutionId,
			IsExecutionTimeout = timedOut
		};
	}

	private static string GetDataString(Dictionary<string, object> data, string key)
	{
		try
		{
			return data != null && data.TryGetValue(key, out object value) ? Convert.ToString(value) ?? string.Empty : string.Empty;
		}
		catch (Exception error)
		{
			// A node's diagnostic value must not prevent run cleanup.
			logger.Warn($"Cannot read flow completion detail '{key}'.", error);
			return string.Empty;
		}
	}
}
