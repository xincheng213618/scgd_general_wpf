using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace FlowEngineLib.Logical;

[STNode("运算", "逻辑或：每轮只转发先到的一路结果。", CategoryOrder = 100)]
public sealed class AnyPathMergeNode : CVCommonNode
{
	private static readonly string[] LegacyTitles = { "任一路汇合", "任一路匯合" };
	private readonly ConditionalWeakTable<object, MergeState> states = new();
	private STNodeOption output = STNodeOption.Empty;

	public AnyPathMergeNode()
		: base("OR", "AnyPathMerge", "MG1")
	{
		UseEndCapStyle();
	}

	protected override STNodeEndCap EndCap => STNodeEndCap.Middle;
	protected override int MinimumNodeWidth => STNodeEndCap.MinimumWidth;
	protected override IReadOnlyList<string> PreviousTitles => LegacyTitles;

	protected override void OnCreate()
	{
		base.OnCreate();
		STNodeOption inputA = InputOptions.Add("IN_A", typeof(CVStartCFC), bSingle: true);
		var inputB = new STNodeOption("IN_B", typeof(CVStartCFC), bSingle: true) { DisplayAnchor = inputA };
		InputOptions.Add(inputB);
		output = OutputOptions.Add("OUT", typeof(CVStartCFC), bSingle: false);
		inputA.DataTransfer += Input_DataTransfer;
		inputB.DataTransfer += Input_DataTransfer;
	}

	private void Input_DataTransfer(object sender, STNodeOptionEventArgs e)
	{
		if (e.Status != ConnectionStatus.Connected || e.Data is not CVStartCFC start) return;

		// Copies of a signal share the run, even if the serial number is reused for a later run.
		object scope = (object)start.RepeatRun ?? start.RuntimeResources;
		if (start.IsPaused) states.Remove(scope);
		else if (start.FlowStatus == FlowStatus.Completed && start.HasFinished)
		{
			// End can finish synchronously while the same output is still delivering to B.
			// The completion broadcast from Start must reach downstream cleanup exactly once.
			if (!states.GetOrCreateValue(start.RuntimeResources).TryForwardCompletion()) return;
		}
		else if (start.IsRunning && !start.TryGetStopStatus(out _))
		{
			if (start.IsRetired) return;
			start = states.GetOrCreateValue(scope).TakeFirst(start);
			if (start == null || start.IsRetired) return;
		}
		output.TransferData(start);
	}

	private sealed class MergeState
	{
		private long lastIteration = -1;
		private CVStartCFC pending;
		private int completionSent;

		internal bool TryForwardCompletion() => Interlocked.Exchange(ref completionSent, 1) == 0;

		internal CVStartCFC TakeFirst(CVStartCFC signal)
		{
			long iteration = signal.RepeatRun == null ? signal.GetLoopVisitId() : signal.RepeatRound;
			lock (this)
			{
				if (iteration < lastIteration) return null;
				if (iteration > lastIteration)
				{
					lastIteration = iteration;
					if (signal.RepeatRun == null) return signal;

					// A repeat region admits each connected input once and requires both before
					// accepting output. Keep the first result until the second arrival opens that barrier.
					pending = new CVStartCFC(signal);
					return null;
				}

				CVStartCFC first = pending;
				pending = null;
				return first;
			}
		}
	}
}
