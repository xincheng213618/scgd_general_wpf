using System.Threading;

namespace FlowEngineLib;

internal sealed class LoopDataInfo
{
	private static long nextVisitId;

	public readonly bool HasNext;

	public readonly int Step;

	internal long VisitId { get; }

	internal LoopDataInfo(int step, bool hasNext)
	{
		Step = step;
		HasNext = hasNext;
		VisitId = Interlocked.Increment(ref nextVisitId);
	}
}
