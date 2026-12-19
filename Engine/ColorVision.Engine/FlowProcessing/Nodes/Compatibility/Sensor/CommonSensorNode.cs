using ColorVision.Engine.PropertyEditor;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;
using System.ComponentModel;

namespace FlowEngineLib;

[STNode("传感器", CategoryOrder = 700)]
[STNodeSerializationModel("FlowEngineLib.dll|FlowEngineLib.CommonSensorNode")]
public class CommonSensorNode : CVBaseServerNode
{
    private CommCmdType cmdType;
    private string cmdSend = string.Empty;
    private string cmdReceive = string.Empty;
    private STNodeEditText<CommCmdType>? typeControl;
    private STNodeEditText<string>? sendControl;
    private STNodeEditText<string>? receiveControl;

    public CommonSensorNode() : base("通用传感器", "Sensor", "SVR.Sensor.Default", "DEV.Sensor.Default")
    {
        operatorCode = "ExecCmd";
        Height += 75;
    }

    [STNodeProperty("参数模板", "参数模板名称", true)]
    [PropertyEditorType(typeof(SensorTemplatePropertiesEditor))]
    public string TempName
    {
        get => _TempName;
        set
        {
            setTempName(value);
            OnPropertyChanged();
        }
    }

    [STNodeProperty("指令类型", "指令类型", true)]
    public CommCmdType CmdType
    {
        get => cmdType;
        set
        {
            cmdType = value;
            if (typeControl != null) typeControl.Value = value;
            OnPropertyChanged();
        }
    }

    [STNodeProperty("发送指令", "发送指令", true)]
    public string CmdSend
    {
        get => cmdSend;
        set
        {
            cmdSend = value;
            if (sendControl != null) sendControl.Value = value;
            OnPropertyChanged();
        }
    }

    [STNodeProperty("接收指令", "接收指令", true)]
    public string CmdReceive
    {
        get => cmdReceive;
        set
        {
            cmdReceive = value;
            if (receiveControl != null) receiveControl.Value = value;
            OnPropertyChanged();
        }
    }

    [STNodeProperty("IgnoreErrors", "IgnoreErrors", true)]
    public bool IgnoreErrors
    {
        get => _ignoreErrors;
        set
        {
            _ignoreErrors = value;
            OnPropertyChanged();
        }
    }

    protected override void OnCreate()
    {
        base.OnCreate();
        CreateTempControl(m_custom_item);
        m_custom_item.Y += 25;
        typeControl = CreateControl(typeof(STNodeEditText<CommCmdType>), m_custom_item, "指令类型:", CmdType);
        m_custom_item.Y += 25;
        sendControl = CreateStringControl(m_custom_item, "发送指令:", CmdSend);
        m_custom_item.Y += 25;
        receiveControl = CreateStringControl(m_custom_item, "接收指令:", CmdReceive);
    }

    protected override object getBaseEventData(CVStartCFC start) =>
        new CommSensorData(_TempId, _TempName, CmdType, CmdSend, CmdReceive);
}
