using FlowEngineLib.MQTT;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib;

[STNode("全局", CategoryOrder = 0)]
[System.Obsolete("Value display Hub is retained only for loading existing flows.")]
public class DisplayHub : STNodeInHub
{
	public DisplayHub()
		: base(bSingle: true, "值显示HUB")
	{
	}

	protected override void DoInputDataTransfer(STNodeOption sender, STNodeOptionEventArgs e)
	{
		if (e.Status != ConnectionStatus.Connected || e.Data == null)
		{
			SetOptionText(sender, "--");
			return;
		}
		string text = ((!(e.Data.GetType() == typeof(MQActionEvent))) ? JsonConvert.SerializeObject(e.Data, Formatting.None) : ((MQActionEvent)e.Data).Message);
		SetOptionText(sender, text ?? "");
	}
}
