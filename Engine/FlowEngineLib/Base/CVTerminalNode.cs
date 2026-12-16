using System.Drawing;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Base;

/// <summary>Start and End share a single title band with main and loop ports along its edge.</summary>
public abstract class CVTerminalNode : CVDeviceNode
{
	protected CVTerminalNode(string title, string nodeType, string nodeName)
		: base(title, nodeType, nodeName, "DEV01")
	{
		ItemHeight = 22;
		TitleHeight = 2 * ItemHeight;
	}

	protected override int OptionRowsTop => 0;
	protected override int MinimumNodeWidth => 112;
	protected override int MinimumNodeHeight => TitleHeight;
	protected override bool ShouldDrawOptionText(STNodeOption op) => false;

	protected override void OnCreate()
	{
		base.OnCreate();
		TitleColor = Color.FromArgb(200, Color.Goldenrod);
	}

	protected override void OnCreated()
	{
		// Detached template drafts have no editor to measure them. Keep automatic sizing for renamed titles.
		SetFixedSize(MinimumNodeWidth, MinimumNodeHeight);
		base.OnCreated();
	}
}
