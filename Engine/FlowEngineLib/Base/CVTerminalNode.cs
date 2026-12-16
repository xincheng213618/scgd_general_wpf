using System.Drawing;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Base;

/// <summary>Start and End use the full height for the title but keep the standard port rows.</summary>
public abstract class CVTerminalNode : CVDeviceNode
{
	protected CVTerminalNode(string title, string nodeType, string nodeName)
		: base(title, nodeType, nodeName, "DEV01")
	{
		TitleHeight = StandardNodeMinHeight;
		Font = new Font("Segoe UI", 9f, FontStyle.Regular);
	}

	protected override int OptionRowsTop => DefaultTitleHeight;
	protected override int MinimumNodeWidth => 96;
	protected override bool ShouldDrawOptionText(STNodeOption op) => false;

	protected override void OnCreated()
	{
		// Detached template drafts have no editor to measure them. Keep automatic sizing for renamed titles.
		SetFixedSize(MinimumNodeWidth, MinimumNodeHeight);
		base.OnCreated();
	}
}
