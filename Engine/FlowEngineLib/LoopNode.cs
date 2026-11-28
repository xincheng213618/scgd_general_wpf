using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib;

[STNode("运算", CategoryOrder = 100)]
[FlowNodeDocumentation(
	"循环节点说明",
	Usage = "循环节点用法",
	Processing = "循环节点处理顺序",
	Notes = "循环节点注意事项")]
public class LoopNode : CVDeviceNode
{
	private STNodeOption m_in_start;

	private STNodeOption m_op_end;

	private STNodeOption m_in_next;

	private float m_begin_val;

	private float m_end_val;

	private float m_step_val;

	private readonly ConcurrentDictionary<string, LoopDataModel> m_actionBegin = new();

	private STNodeEditText<string> m_ctrl_editText;

	[STNodeProperty("起始值", "循环起始值说明")]
	public float BeginVal
	{
		get
		{
			return m_begin_val;
		}
		set
		{
			m_begin_val = value;
			updateUI(null);
			OnPropertyChanged();
		}
	}

	[STNodeProperty("结束值", "循环结束值说明")]
	public float EndVal
	{
		get
		{
			return m_end_val;
		}
		set
		{
			m_end_val = value;
			updateUI(null);
			OnPropertyChanged();
		}
	}

	[STNodeProperty("单步值", "循环步长说明")]
	public float StepVal
	{
		get
		{
			return m_step_val;
		}
		set
		{
			m_step_val = value;
			updateUI(null);
			OnPropertyChanged();
		}
	}

	public LoopNode()
		: base("LoopNode", "Loop", "LP1", "DEV01")
	{
		m_begin_val = 1f;
		m_step_val = 1f;
		m_end_val = 5f;
		base.AutoSize = false;
		base.Width = StandardNodeWidth;
		base.Height = 100;
		base.TitleHeight += 10;
	}

    public override string OnGetDrawTitle()
	{
		return $"{base.Title}\r\n{base.NodeName}";
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		base.TitleColor = Color.FromArgb(200, Color.Goldenrod);
		m_in_start = base.InputOptions.Add("IN", typeof(CVStartCFC), bSingle: true);
		m_in_next = base.InputOptions.Add("IN_LP_NEXT", typeof(CVLoopCFC), bSingle: true);
		m_op_end = base.OutputOptions.Add("OUT", typeof(CVStartCFC), bSingle: false);
		m_in_start.DataTransfer += m_in_start_DataTransfer;
		m_in_next.DataTransfer += m_in_next_DataTransfer;
		m_ctrl_editText = CreateControl(typeof(STNodeEditText<string>), new Rectangle(5, 45, base.Width - 10, OptionItemHeight), "Value:", string.Empty);
		updateUI(null);
	}

	private void updateUI(LoopDataModel loopData)
	{
		if (loopData == null)
		{
			m_ctrl_editText.Value = string.Format("{1}-{2}/{0}", m_step_val, m_begin_val, m_end_val);
		}
		else
		{
			m_ctrl_editText.Value = $"{loopData.m_cur_step}:{loopData.m_cur_val}/{m_end_val}";
		}
	}

	private void stop(CVStartCFC action, bool clearLabel)
	{
		if (action == null)
		{
			m_actionBegin.Clear();
		}
		else if (!m_actionBegin.TryGetValue(action.SerialNumber, out LoopDataModel loop)
			|| !ReferenceEquals(loop.startCFC.RuntimeResources, action.RuntimeResources)
			|| !m_actionBegin.TryRemove(new KeyValuePair<string, LoopDataModel>(action.SerialNumber, loop)))
		{
			return;
		}
		if (clearLabel) updateUI(null);
	}

	private void m_in_start_DataTransfer(object sender, STNodeOptionEventArgs e)
	{
		if (HasData(e))
		{
			CVStartCFC cVStartCFC = (CVStartCFC)e.Data;
			if (cVStartCFC.IsRunning && !cVStartCFC.HasFinished && !cVStartCFC.RuntimeResources.IsDisposed)
			{
				LoopDataModel loop = new(m_begin_val, m_end_val, m_step_val, cVStartCFC);
				// A retry can start after the previous run is retired but before its stop signal arrives here.
				LoopDataModel active = m_actionBegin.AddOrUpdate(cVStartCFC.SerialNumber, loop, (_, current) =>
					current.startCFC.HasFinished || current.startCFC.RuntimeResources.IsDisposed ? loop : current);
				if (ReferenceEquals(active, loop))
				{
					doOutput(loop);
					return;
				}
			}
			m_op_end.TransferData(cVStartCFC);
			if (!cVStartCFC.IsRunning) stop(cVStartCFC, clearLabel: true);
		}
		else
		{
			stop(null, clearLabel: true);
		}
	}

	private void m_in_next_DataTransfer(object sender, STNodeOptionEventArgs e)
	{
		if (HasData(e) && e.Data is CVLoopCFC next && !string.IsNullOrEmpty(next.SerialNumber)
			&& m_actionBegin.TryGetValue(next.SerialNumber, out LoopDataModel loop) && next.TryAccept(loop.startCFC, NodeName))
		{
			loop.Next();
			doOutput(loop);
		}
	}

	internal LoopDataInfo GetLoopVisit(CVStartCFC source)
	{
		if (!m_actionBegin.TryGetValue(source.SerialNumber, out LoopDataModel loop)) return null;
		CVStartCFC action = loop.startCFC;
		return action is { IsRunning: true, HasFinished: false } && ReferenceEquals(action.RuntimeResources, source.RuntimeResources)
			&& action.Data.TryGetValue(NodeName, out object marker) ? marker as LoopDataInfo : null;
	}

	private void doOutput(LoopDataModel loopData)
	{
		CVStartCFC action = loopData.startCFC;
		if (action.HasFinished || action.RuntimeResources.IsDisposed)
		{
			stop(action, clearLabel: false);
			return;
		}
		updateUI(loopData);
		bool hasNext = !loopData.IsEnd();
		action.Data[base.NodeName] = new LoopDataInfo(loopData.m_cur_step, hasNext);
		action.AddTTL(loopData.startTime);
		// A downstream action retained from an earlier visit must still identify that visit.
		m_op_end.TransferData(new CVStartCFC(action) { WasDispatched = action.WasDispatched });
		if (!hasNext) stop(action, clearLabel: false);
	}
}
