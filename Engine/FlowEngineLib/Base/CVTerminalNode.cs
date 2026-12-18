using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Base;

/// <summary>Start and End use the full height for the title but keep the standard port rows.</summary>
public abstract class CVTerminalNode : CVDeviceNode
{
	protected CVTerminalNode(string title, string nodeType, string nodeName)
		: base(title, nodeType, nodeName, "DEV01")
	{
		UseEndCapStyle();
	}

	protected override int MinimumNodeWidth => STNodeEndCap.MinimumWidth;
}
