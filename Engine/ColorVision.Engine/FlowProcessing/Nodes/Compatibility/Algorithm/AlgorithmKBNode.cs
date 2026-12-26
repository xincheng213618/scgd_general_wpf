#nullable disable
using System.ComponentModel;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Algorithm.Local;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Node.Algorithm;

[STNode("Algorithm", CategoryOrder = 320)]
[STNodeSerializationModel("FlowEngineLib.dll|FlowEngineLib.Node.Algorithm.AlgorithmKBNode")]
[FlowNodeDocumentation("检测键盘按键与光晕，输出两行 RAW 数据供校正和实时 POI 使用。",
    Notes = "本地相机或本地加载的 RAW 帧可直接调用已安装的 CVAlgorithm.dll。节点显式指定图像文件，或缺少可用的帧、模板、算法库时沿用服务请求。")]
public class AlgorithmKBNode : CVBaseServerNode
{
    public override bool RequiresRemoteService => !LocalKeyboardExecution.CanRunLocally(this);

    protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request)
        => m_trans_action.TryGetValue(request.SerialNumber, out var transaction)
            ? LocalKeyboardExecution.TryCreate(transaction.trans_action, request) : null;

	private string _CaliTemplate;

	[STNodeProperty("参数模板", "参数模板", true)]
	[PropertyEditorType(typeof(KbTemplatePropertiesEditor))]
	public string TempName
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

	[STNodeProperty("图像文件", "图像文件", true)]
	[System.ComponentModel.DataAnnotations.Display(Order = -100)]
	[System.ComponentModel.PropertyEditorTypeAttribute(typeof(System.ComponentModel.TextSelectFilePropertiesEditor))]
	public string ImgFileName
	{
		get
		{
			return _ImgFileName;
		}
		set
		{
			_ImgFileName = value;
			OnPropertyChanged();
		}
	}

	public AlgorithmKBNode()
		: base("KB算法", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
	{
		operatorCode = "KB";
		_CaliTemplate = "";
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		m_ctrl_temp = CreateTempControl(m_custom_item, "");
	}

	public override void ApplyCompactNodeDisplay()
	{
		ShowControls = true;
		SetAutoSize(true);
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		KBParam kBParam = new KBParam(_CaliTemplate);
		getPreStepParam(start, kBParam);
		BuildImageParam(kBParam);
		return kBParam;
	}
}
