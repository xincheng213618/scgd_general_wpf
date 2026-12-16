using System;
using System.Collections.Generic;
using System.Linq;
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

	private readonly object actionLock = new();
	private volatile CVStartCFC activeAction;
	private int teardownDepth;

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

	internal volatile FlowEngineControl Controller;
	internal CVStartCFC ActiveAction => activeAction;

	public bool CanAcceptStart => m_op_start != null && m_op_start.ConnectionCount > 0
		&& Controller?.ExecutionBlockReason == null;

	protected int TopicSubscriptionVersion => Volatile.Read(ref topicSubscriptionVersion);

	public bool Running => activeAction != null;

	protected BaseStartNode(string title, int loopNum = 2)
		: base(title, "StartNode", "S1")
	{
		LoopNum = loopNum;
		topicServer = new Dictionary<string, List<CVBaseServerNode>>();
		topicServerProxy = new Dictionary<string, List<CVServiceProxy>>();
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

	private void m_op_start_DisConnected(object sender, STNodeOptionEventArgs e)
	{
		var output = (STNodeOption)sender;
		SetOptionText(output, "OUT_START");
		DoStartDisConnected(output, e);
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

	internal bool TryDispatch(CVStartCFC action, CancellationToken cancellationToken)
	{
		string blockReason = Controller?.ExecutionBlockReason;
		if (blockReason != null) { logger.Warn(blockReason); return false; }
		lock (actionLock)
		{
			// A stop before registration sees no action. Check again while admitting this run.
			cancellationToken.ThrowIfCancellationRequested();
			if (teardownDepth > 0 || activeAction != null || m_op_start.ConnectionCount == 0)
				return false;
			action.SetStartNode(this);
			activeAction = action;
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
				action.TryFinish(() => action.SetActionType(ActionTypeEnum.Fail));
			}
			catch (Exception error)
			{
				logger.Error($"Failed to clean up flow startup for {action.SerialNumber}.", error);
			}
			throw;
		}
	}

	// Only a new Start allocates resources. Pause, resume, Stop and Fail target the current SN.
	internal void DispatchCommand(ActionTypeEnum command, string serialNumber)
	{
		FlowEngineControl controller = Controller;
		if (command == ActionTypeEnum.Stop && controller != null)
		{
			controller.StopFromCommand(this, serialNumber);
			return;
		}
		CVStartCFC current = GetCFC(serialNumber);
		if (current == null)
		{
			// Detached nodes can still receive queued MQTT or property callbacks.
			if (command == ActionTypeEnum.Start && !Running && controller != null)
				_ = controller.StartFromCommandAsync(this, serialNumber);
			return;
		}

		if (command == ActionTypeEnum.Stop)
			TryStopRun(current);
		else if (command == ActionTypeEnum.Fail)
			current.TryFinish(() => current.SetActionType(ActionTypeEnum.Fail));
		else if (current.ActionType != command && m_op_start.ConnectionCount > 0 && !current.IsRetired)
		{
			current.SetActionType(command);
			SetOptionText(m_op_start, current.SerialNumber);
			m_op_start.TransferData(current);
		}
	}

	internal void DoFinishing(CVStartCFC action)
	{
		lock (actionLock)
		{
			// Branch copies share resources. A retry with the same SN has different resources.
			if (!ReferenceEquals(activeAction?.RuntimeResources, action.RuntimeResources))
				return;
			activeAction = null;
		}

		SetOptionText(m_op_start, $"{action.GetTotalTime().TotalSeconds:F4}s/--");
		foreach (var output in m_op_loop)
		{
			if (output.ConnectionCount > 0)
				SetOptionText(output, "--");
		}
		m_op_start.TransferData(action);
		DoPublishStatus(action.BuildStatusMsg(m_nodeName, m_deviceCode, -1));
	}

	public CVStartCFC GetCFC(string serialNumber)
	{
		var current = activeAction;
		return current != null && string.Equals(current.SerialNumber,
			ColorVision.Common.Utilities.Tool.SanitizeFileName(serialNumber), StringComparison.Ordinal) ? current : null;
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

	internal CVStartCFC TryStartRun(string serialNumber, Action<FlowRuntimeResources> initializeRuntimeResources = null,
		CancellationToken cancellationToken = default)
	{
		serialNumber = ColorVision.Common.Utilities.Tool.SanitizeFileName(serialNumber);
		if (!CanAcceptStart)
		{
			logger.WarnFormat("Flow start rejected because the start node has no connected output => {0}", m_nodeName);
			return null;
		}
		var start = new CVStartCFC(serialNumber) { PersistResults = PersistResults };
		bool dispatched = false;
		try
		{
			initializeRuntimeResources?.Invoke(start.RuntimeResources);
			// The first node can block or finish synchronously, before the engine can await completion.
			using var stopDuringDispatch = cancellationToken.Register(() => TryStopRun(start));
			dispatched = TryDispatch(start, cancellationToken);
			return dispatched ? start : null;
		}
		finally
		{
			if (!dispatched && !start.HasFinished)
			{
				try { start.RuntimeResources.Dispose(); }
				catch (Exception error) { logger.Error($"Failed to release resources for rejected flow {serialNumber}.", error); }
			}
		}
	}

	internal void TryStopRun(CVStartCFC action, bool timedOut = false, bool teardown = false)
	{
		lock (actionLock)
		{
			if (!ReferenceEquals(activeAction, action))
				return;
		}
		// Device cleanup still sees Stop when the caller's execution deadline expires.
		action.TryFinish(() => action.SetActionType(ActionTypeEnum.Stop), timedOut, teardown);
	}

	internal void StopForTeardown()
	{
		CVStartCFC action;
		lock (actionLock)
		{
			teardownDepth++;
			action = activeAction;
		}
		try
		{
			if (action != null)
				TryStopRun(action, teardown: true);
		}
		finally
		{
			lock (actionLock)
				teardownDepth--;
		}
	}

	public virtual void Dispose()
	{
		Controller = null;
		lock (topicSubscriptionsLock)
		{
			topicServer.Clear();
			topicServerProxy.Clear();
			Interlocked.Increment(ref topicSubscriptionVersion);
		}
		Ready = false;
		GC.SuppressFinalize(this);
	}
}
