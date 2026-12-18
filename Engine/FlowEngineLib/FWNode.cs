using System;
using System.ComponentModel;
using System.Drawing;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib;

[STNode("传感器", CategoryOrder = 700)]
public class FWNode : CVBaseServerNode
{
	private int _Port;

	private FWModelType _ModelType;

	private STNodeEditText<int> m_ctrl_port;

	[STNodeProperty("位置", "位置", true)]
	public int Port
	{
		get
		{
			return _Port;
		}
		set
		{
			_Port = value;
			m_ctrl_port.Value = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("类别", "类别", true)]
	public FWModelType ModelType
	{
		get
		{
			return _ModelType;
		}
		set
		{
			_ModelType = value;
			setModelType(value);
			OnPropertyChanged();
		}
	}

	public FWNode()
		: base("滤色轮", "FilterWheel", "SVR.FilterWheel.Default", "DEV.FilterWheel.Default")
	{
		operatorCode = "SetPort";
		_Port = 0;
		_ModelType = FWModelType.FilterWheel;
	}

	// Legacy spectrum wheel nodes can still use the local controller, but must never
	// fall through to SVR.Spectrum, even when no spectrum backend was registered.
	[Browsable(false), JsonIgnore]
	public override bool RequiresRemoteService => ModelType != FWModelType.Spectrum_FilterWheel && base.RequiresRemoteService;

	protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request)
	{
		var execution = base.CreateLocalExecution(request);
		if (execution == null && ModelType == FWModelType.Spectrum_FilterWheel)
			throw new NotSupportedException("光谱仪服务已移除 ND 切位，请改用独立滤轮节点，或在光谱仪上绑定本地滤轮。");
		return execution;
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		Rectangle custom_item = m_custom_item;
		m_ctrl_port = CreateControl(typeof(STNodeEditText<int>), custom_item, "位置:", _Port);
	}

	private void setModelType(FWModelType model)
	{
		switch (model)
		{
		case FWModelType.FilterWheel:
			m_nodeType = model.ToString();
			m_nodeName = "SVR.FilterWheel.Default";
			base.DeviceCode = "DEV.FilterWheel.Default";
			break;
		case FWModelType.Spectrum_FilterWheel:
			m_nodeType = "Spectrum";
			m_nodeName = "SVR.Spectrum.Default";
			base.DeviceCode = "DEV.Spectrum.Default";
			break;
		case FWModelType.Camera_FilterWheel:
			m_nodeType = "Camera";
			m_nodeName = "SVR.Camera.Default";
			base.DeviceCode = "DEV.Camera.Default";
			break;
		}
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		return new FWData(_Port);
	}
}
