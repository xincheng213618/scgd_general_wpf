using FlowEngineLib.Base;
using FlowEngineLib.MQTT;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Node.SMU;

[STNode("源表", CategoryOrder = 400)]
public class SMUSweepModelNode : CVBaseServerNode
{
	protected bool m_IsCloseOutput;

	[STNodeProperty("模板", "模板", true)]
	public string ModelName
	{
		get
		{
			return _TempName;
		}
		set
		{
			setTempName(value);
			OnPropertyChanged();
		}
	}

	[STNodeProperty("关闭输出", "关闭输出", true)]
	public bool IsCloseOutput
	{
		get
		{
			return m_IsCloseOutput;
		}
		set
		{
			m_IsCloseOutput = value;
			OnPropertyChanged();
		}
	}

	public SMUSweepModelNode()
		: base("源表扫描-模板", "SMU", "SVR.SMU.Default", "DEV.SMU.Default")
	{
		operatorCode = "Scan";
		base.Height += 25;
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		CreateTempControl(m_custom_item);
		m_custom_item.Y += 25;
		CreateControl(typeof(STNodeEditText<bool>), m_custom_item, "关闭输出:", m_IsCloseOutput);
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		return new SMUSweepParam(_TempName, m_IsCloseOutput);
	}

	protected override void DispatchRemoteCommand(CVTransAction trans, MQActionEvent action, CVBaseEventCmd command) =>
		SMUBaseNode.DispatchRemoteSweep(trans, action, command, RemoteResultBinderOverride);
}
