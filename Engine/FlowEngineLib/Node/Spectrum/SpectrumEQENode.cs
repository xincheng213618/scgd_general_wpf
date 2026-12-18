using System.Drawing;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using log4net;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Node.Spectrum;

[STNode("光谱仪", CategoryOrder = 500)]
public class SpectrumEQENode : CVBaseServerNode
{
	private static readonly ILog logger = LogManager.GetLogger(typeof(SpectrumNode));

	private float _AFactor;

	private bool _IsCustomVI;

	private float _Voltage;

	private float _Current;

	private float _Temp;

	private int _AveNum;

	private bool _AutoIntTime;

	private bool _IsWithND;

	private bool _SelfDark;

	private bool _AutoInitDark;

	private string _OutputDataFilename;

	private STNodeEditText<bool> m_ctrl_nd;

	private STNodeEditText<float> m_ctrl_editText;

	private STNodeEditText<int> m_ctrl_AveNum;

	private STNodeEditText<string> m_ctrl_Dark;

	[STNodeProperty("修正系数", "修正系数", true)]
	public float AFactor
	{
		get
		{
			return _AFactor;
		}
		set
		{
			_AFactor = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("自定义电压/流", "自定义电压/流", true)]
	public bool IsCustomVI
	{
		get
		{
			return _IsCustomVI;
		}
		set
		{
			_IsCustomVI = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("电压 (V)", "自定义电压，单位 V", true)]
	public float Voltage
	{
		get
		{
			return _Voltage;
		}
		set
		{
			_Voltage = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("电流 (mA)", "自定义电流，单位 mA，与服务请求保持一致", true)]
	public float Current
	{
		get
		{
			return _Current;
		}
		set
		{
			_Current = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("积分时间", "积分时间", true)]
	public float Temp
	{
		get
		{
			return _Temp;
		}
		set
		{
			_Temp = value;
			m_ctrl_editText.Value = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("平均次数", "平均次数", true)]
	public int AveNum
	{
		get
		{
			return _AveNum;
		}
		set
		{
			_AveNum = value;
			m_ctrl_AveNum.Value = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("自动积分", "自动积分", true)]
	public bool AutoIntTime
	{
		get
		{
			return _AutoIntTime;
		}
		set
		{
			_AutoIntTime = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("启用ND", "启用ND滤轮(自动曝光)", true)]
	public bool IsWithND
	{
		get
		{
			return _IsWithND;
		}
		set
		{
			_IsWithND = value;
			m_ctrl_nd.Value = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("自适应校零", "自适应校零", true)]
	public bool SelfDark
	{
		get
		{
			return _SelfDark;
		}
		set
		{
			_SelfDark = value;
			setDarkDis();
			OnPropertyChanged();
		}
	}

	[STNodeProperty("自动校零", "自动校零", true)]
	public bool AutoInitDark
	{
		get
		{
			return _AutoInitDark;
		}
		set
		{
			_AutoInitDark = value;
			setDarkDis();
			OnPropertyChanged();
		}
	}

	[STNodeProperty("输出文件", "输出文件", true)]
	public string OutputDataFilename
	{
		get
		{
			return _OutputDataFilename;
		}
		set
		{
			_OutputDataFilename = value;
			OnPropertyChanged();
		}
	}

	public SpectrumEQENode()
		: base("EQE", "Spectrum", "SVR.Spectrum.Default", "DEV.Spectrum.Default")
	{
		operatorCode = "EQE.GetData";
		_IsCustomVI = false;
		_Voltage = 0f;
		_Current = 0f;
		_Temp = 100f;
		_AveNum = 1;
		_AFactor = 1f;
		_OutputDataFilename = "EQEData.json";
		_AutoIntTime = false;
		_SelfDark = false;
		base.Height += 75;
	}

	private void setDarkDis()
	{
		m_ctrl_Dark.Value = GetDarkDis();
	}

	private void setValue(SPCommCmdType _Cmd)
	{
		if (_Cmd == SPCommCmdType.校零)
		{
			m_ctrl_editText.Visable = false;
			m_ctrl_AveNum.Visable = false;
			m_ctrl_Dark.Visable = false;
			operatorCode = "InitDark";
		}
		else
		{
			m_ctrl_editText.Visable = true;
			m_ctrl_AveNum.Visable = true;
			m_ctrl_Dark.Visable = true;
			operatorCode = "EQE.GetData";
		}
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		Rectangle custom_item = m_custom_item;
		m_ctrl_nd = CreateControl(typeof(STNodeEditText<bool>), custom_item, "启用ND:", _IsWithND);
		custom_item.Y += 25;
		m_ctrl_editText = CreateControl(typeof(STNodeEditText<float>), custom_item, "积分时间:", _Temp);
		custom_item.Y += 25;
		m_ctrl_AveNum = CreateControl(typeof(STNodeEditText<int>), custom_item, "平均次数:", _AveNum);
		custom_item.Y += 25;
		m_ctrl_Dark = CreateControl(typeof(STNodeEditText<string>), custom_item, "自动/自适应:", GetDarkDis());
	}

	private string GetDarkDis()
	{
		return string.Format("{0}/{1}", _AutoInitDark ? "T" : "F", _SelfDark ? "T" : "F");
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		SMUResultData sMUResultData = GetSMUResult(start);
		if (_IsCustomVI)
		{
			if (sMUResultData == null)
			{
				sMUResultData = new SMUResultData
				{
					Channel = SMUChannelType.A,
					V = _Voltage,
					I = _Current,
					MasterId = 0,
					MasterResultType = 200
				};
			}
			else
			{
				sMUResultData.V = _Voltage;
				sMUResultData.I = _Current;
			}
		}
		if (RequiresRemoteService)
		{
			// Remote services resolve the electrical input from the preceding result.
			// Local EQE must keep its measured V/I and original SMU association.
			AlgorithmPreStepParam previous = new();
			getPreStepParam(start, previous);
			sMUResultData ??= new SMUResultData();
			sMUResultData.MasterId = previous.MasterId;
			sMUResultData.MasterResultType = previous.MasterResultType;
		}
		return new SpectrumEQEParamData
		{
			IntegralTime = _Temp,
			NumberOfAverage = _AveNum,
			AutoIntegration = _AutoIntTime,
			SelfAdaptionInitDark = _SelfDark,
			AutoInitDark = _AutoInitDark,
			AFactor = _AFactor,
			OutputDataFilename = _OutputDataFilename,
			SMUData = sMUResultData
		};
	}
}
