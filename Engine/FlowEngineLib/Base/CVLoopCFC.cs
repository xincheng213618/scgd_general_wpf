using System;
using System.Threading;
using FlowEngineLib.Start;
using Newtonsoft.Json;

namespace FlowEngineLib.Base;

public class CVLoopCFC
{
	private readonly FlowRuntimeResources runtime;
	private readonly LoopDataInfo visit;
	private int accepted;

	[JsonIgnore]
	public BaseStartNode StartNode;

	public string SerialNumber;

	public string NodeName;

	public CVLoopCFC(CVStartCFC startCFC, string nodeName)
		: this(startCFC.GetStartNode(), startCFC.GetSerialNumber(), nodeName, startCFC)
	{
	}

	public CVLoopCFC(BaseStartNode startNode, string serialNumber, string nodeName)
		: this(startNode, serialNumber, nodeName, startNode?.GetCFC(serialNumber))
	{
	}

	private CVLoopCFC(BaseStartNode startNode, string serialNumber, string nodeName, CVStartCFC source)
	{
		StartNode = startNode;
		SerialNumber = serialNumber;
		NodeName = nodeName;
		runtime = source?.RuntimeResources;
		if (nodeName != null && source?.Data.TryGetValue(nodeName, out object marker) == true)
			visit = marker as LoopDataInfo;
	}

	internal bool MatchesActiveRun(CVStartCFC action) =>
		runtime != null && action is { IsRunning: true, HasFinished: false } && ReferenceEquals(runtime, action.RuntimeResources) && !runtime.IsDisposed;

	internal bool TryAccept(CVStartCFC action, string loopName)
	{
		return MatchesActiveRun(action) && string.Equals(NodeName, loopName, StringComparison.Ordinal)
			&& action.Data.TryGetValue(loopName, out object marker) && marker is LoopDataInfo { HasNext: true } current
			&& (visit == null || ReferenceEquals(visit, current))
			&& Interlocked.Exchange(ref accepted, 1) == 0 && current.TryAcceptFeedback();
	}

	internal void DoLoopNextAction()
	{
		StartNode?.DoLoopNextAction(this);
	}
}
