using System;
using System.Collections.Generic;
using System.Drawing;
using FlowEngineLib.Base;
using log4net;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Logical;

[STNode("运算", "逻辑与：同一轮所有已连接的分支到齐后继续。", CategoryOrder = 100)]
public class LogicalANDNode : STNodeInHub
{
	public static readonly ILog logger = LogManager.GetLogger(typeof(LogicalANDNode));
	private readonly BranchJoinInputs joinInputs = new();

	private STNodeOption m_op_result;

	public LogicalANDNode()
		: base(bSingle: true, "AND")
	{
		UseEndCapStyle();
	}

	protected override STNodeEndCap EndCap => STNodeEndCap.Middle;

	protected override IReadOnlyList<string> PreviousTitles => LegacyTitles;
	private static readonly string[] LegacyTitles = { "逻辑与", "邏輯與", "LogicalAND" };

	protected override void OnCreate()
	{
		base.OnCreate();
		m_op_result = base.OutputOptions.Add("OUT", typeof(CVStartCFC), bSingle: false);
	}

	protected override Point OnSetOptionDotLocation(STNodeOption op, Point pt, int nIndex)
	{
		return op.IsInput ? new Point(pt.X, Top + OptionRowsTop + (ItemHeight - op.DotSize) / 2) : pt;
	}

	protected override void OnDrawBody(DrawingTools dt)
	{
		STNodeOption visibleInput = GetVisibleInputOption();
		if (visibleInput != null)
		{
			base.OnDrawOptionDot(dt, visibleInput);
		}

		base.OnDrawOptionDot(dt, m_op_result);
	}

	private STNodeOption GetVisibleInputOption()
	{
		STNodeOption fallback = null;
		foreach (STNodeOption inputOption in InputOptions)
		{
			fallback = inputOption;
			if (inputOption.ConnectionCount > 0)
			{
				return inputOption;
			}
		}
		return fallback;
	}

	protected override void DoInputConnected(STNodeOption sender, STNodeOptionEventArgs e)
	{
		base.DoInputConnected(sender, e);
		// Adding the next free input no longer changes the size, so position it explicitly.
		SetOptionsLocation();
	}

	public override void OnLoadNode(Dictionary<string, byte[]> dic)
	{
		base.OnLoadNode(dic);
		// The hub restores its remaining slots after STNode has measured the saved title.
		SetOptionsLocation();
	}

	protected override void DoInputDataTransfer(STNodeOption sender, STNodeOptionEventArgs e)
	{
		if (e.Status == ConnectionStatus.Connected && e.Data != null)
		{
			if (e.TargetOption.DataType == typeof(CVStartCFC))
			{
				CVStartCFC cVStartCFC = e.Data as CVStartCFC;
				cVStartCFC.NormalizeStopStatus();
				if (cVStartCFC.IsPaused)
				{
					DoResultOutTransferData(cVStartCFC);
				}
				else if (ShouldEndFlowImmediately(cVStartCFC))
				{
					EnsureStopData(cVStartCFC);
					cVStartCFC.TryFinish();
					joinInputs.ClearRun(InputOptions, cVStartCFC);
					DoResultOutTransferData(cVStartCFC);
				}
				else
				{
					CVStartCFC[] inputs = joinInputs.Collect(InputOptions, sender, cVStartCFC);
					if (inputs != null && !cVStartCFC.HasFinished)
						CompleteJoin(cVStartCFC, inputs);
				}
			}
		}
		else
		{
			DoResultOutTransferData(null);
		}
		setDisplayData();
	}

	private void CompleteJoin(CVStartCFC action, CVStartCFC[] inputs)
	{
		int masterId = -1;
		FlowStatus status = FlowStatus.Runing;
		CVStartCFC stoppedInput = null;
		CVStartCFC resultInput = null;
		foreach (CVStartCFC input in inputs)
		{
			if (input == null) continue;
			input.NormalizeStopStatus();
			if (!input.IsRunning)
			{
				status = input.FlowStatus;
				stoppedInput ??= input;
			}
			if (action.IsRunning && masterId < 0 && input.Data.TryGetValue("MasterId", out object value))
			{
				masterId = Convert.ToInt32(value);
				resultInput = input;
			}
		}
		if (stoppedInput != null)
		{
			CopyStopData(stoppedInput, action);
			action.FlowStatus = status;
			EnsureStopData(action);
			action.TryFinish();
			DoResultOutTransferData(action, masterId);
			return;
		}

		var output = new CVStartCFC(action);
		// The join owns its captured input snapshots. Keep the result and its provider data together.
		if (resultInput != null)
			output.Data = resultInput.Data;
		DoResultOutTransferData(output, masterId);
	}

	private static bool ShouldEndFlowImmediately(CVStartCFC start)
	{
		return start.TryGetStopStatus(out _);
	}

	private void EnsureStopData(CVStartCFC start)
	{
		if (start == null || !ShouldEndFlowImmediately(start))
		{
			return;
		}
		string nodeName = base.Title;
		if (start.Data.TryGetValue("ErrorNodeName", out object errorNodeNameObj))
		{
			string errorNodeName = Convert.ToString(errorNodeNameObj);
			if (!string.IsNullOrWhiteSpace(errorNodeName))
			{
				nodeName = errorNodeName;
			}
			else
			{
				start.Data["ErrorNodeName"] = nodeName;
			}
		}
		else
		{
			start.Data["ErrorNodeName"] = nodeName;
		}
		if (!start.Data.ContainsKey(nodeName))
		{
			start.Data[nodeName] = start.FlowStatus.ToString();
		}
	}

	private static void CopyStopData(CVStartCFC source, CVStartCFC target)
	{
		if (source == null || target == null)
		{
			return;
		}
		foreach (var item in source.Data)
		{
			target.Data[item.Key] = item.Value;
		}
	}

	private void DoResultOutTransferData(CVStartCFC data, int masterId = -1)
	{
		if (data != null && data.IsRunning)
		{
			data.Data["MasterId"] = masterId;
			logger.DebugFormat("ResultOut => MasterId={0}", masterId);
		}
		m_op_result.TransferData(data);
	}

	private void setDisplayData()
	{
		try
		{
			for (int i = 0; i < base.InputOptionsCount; i++)
			{
				STNodeOption sTNodeOption = base.InputOptions[i];
				if (sTNodeOption == null || sTNodeOption.DataType != typeof(CVStartCFC))
				{
					continue;
				}

				object data = sTNodeOption.Data;
				if (data is not CVStartCFC cVStartCFC)
				{
					SetOptionText(sTNodeOption, "--");
					if (data != null)
					{
						logger.WarnFormat("{0} input display ignored invalid data type. Option={1}, DataType={2}, ValueType={3}",
							base.Title,
							sTNodeOption.Text,
							sTNodeOption.DataType?.FullName ?? "<null>",
							data.GetType().FullName);
					}
					continue;
				}

				SetOptionText(sTNodeOption, cVStartCFC.ActionType.ToString());
			}
		}
		catch (Exception ex)
		{
			logger.Warn("Failed to update LogicalAND display data.", ex);
		}
	}

}
