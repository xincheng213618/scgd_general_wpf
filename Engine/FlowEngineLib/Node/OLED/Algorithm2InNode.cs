using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using log4net;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Node.OLED;

[STNode("Algorithm", CategoryOrder = 320)]
[FlowNodeDocumentation("MTF 和十字计算使用 IN_IMG 的当前 RAW 帧和 IN_ROI 的布点结果。匹配本机服务算法库和模板时自动在本地计算。",
	Notes = "本地执行沿用原算法模板及结果格式。没有可用的本地输入或算法库时使用原服务，SFR 继续由服务执行。")]
public class Algorithm2InNode : CVBaseServerNodeHub
{
	private static readonly ILog logger = LogManager.GetLogger(typeof(Algorithm2InNode));

	private int _OrderIndex;

	private Algorithm2Type _Algorithm;

	private bool _IsAdd;

	private STNodeEditText<Algorithm2Type> m_ctrl_editText;

	[STNodeProperty("算子", "算子", true)]
	public Algorithm2Type Algorithm
	{
		get
		{
			return _Algorithm;
		}
		set
		{
			_Algorithm = value;
			setAlgorithmType();
			OnPropertyChanged();
		}
	}

	[STNodeProperty("参数模板", "参数模板", true)]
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

	[STNodeProperty("是否新增", "是否新增", true)]
	public bool IsAdd
	{
		get
		{
			return _IsAdd;
		}
		set
		{
			_IsAdd = value;
			OnPropertyChanged();
		}
	}

	public Algorithm2InNode()
		: base("AI算法2", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
	{
		operatorCode = "MTF";
		_Algorithm = Algorithm2Type.MTF;
		_TempName = "";
		_TempId = -1;
		m_in_text = "IN_IMG";
		m_in_textHub[0] = "IN_IMG";
		m_in_textHub[1] = "IN_ROI";
		base.Height += 25;
		_IsAdd = false;
		_OrderIndex = -1;
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		m_ctrl_editText = CreateControl(typeof(STNodeEditText<Algorithm2Type>), m_custom_item, "算子:", _Algorithm);
		m_custom_item.Y += 25;
		CreateTempControl(m_custom_item);
	}

	private void setAlgorithmType()
	{
		m_ctrl_editText.Value = _Algorithm;
		switch (_Algorithm)
		{
		case Algorithm2Type.MTF:
			operatorCode = "MTF";
			break;
		case Algorithm2Type.SFR:
			operatorCode = "SFR";
			break;
		case Algorithm2Type.十字计算:
			operatorCode = "FindCross";
			break;
		default:
			operatorCode = string.Empty;
			break;
		}
		base.nodeEvent?.Invoke(this, new FlowEngineNodeEventArgs());
	}

	// The host must bind both branches while this request's hub snapshot is active.
	public (CVStartCFC Image, CVStartCFC Roi) GetExecutionInputs() => (GetInputAction(0), GetInputAction(1));

	protected override object getBaseEventData(CVStartCFC start)
	{
		if (string.IsNullOrEmpty(operatorCode))
			throw new System.NotSupportedException($"算法编号 {(int)_Algorithm} 已退役或不受支持，请重新选择受支持的算子。");
		AlgorithmPreStepParam algorithmPreStepParam = new AlgorithmPreStepParam();
		Algorithm2InParam algorithm2InParam = new Algorithm2InParam(_IsAdd, -1, _OrderIndex, bufferLen: 1024);
		getPreStepParam(0, algorithm2InParam);
		getPreStepParam(1, algorithmPreStepParam);
		algorithm2InParam.POI_MasterId = algorithmPreStepParam.MasterId;
		algorithm2InParam.TemplateParam = BuildTemp();
		algorithm2InParam.SMUData = GetSMUResult(start);
		return algorithm2InParam;
	}
}
