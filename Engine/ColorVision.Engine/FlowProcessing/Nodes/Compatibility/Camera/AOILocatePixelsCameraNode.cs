#nullable disable
using System.ComponentModel;
using ColorVision.Engine.PropertyEditor;
using System.Drawing;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.Node.Algorithm;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib;

[STNode("相机", CategoryOrder = 200, NodeOrder = 120)]
[System.Obsolete("Hidden from the node catalog; retained for loading existing flows.")]
[STNodeSerializationModel("FlowEngineLib.dll|FlowEngineLib.AOILocatePixelsCameraNode")]
public class AOILocatePixelsCameraNode : CVBaseServerNode
{
	private ImgSaveBppMode _ImgSaveMode;

	protected string _ImgSaveName;

	protected int _AvgCount;

	protected float _Gain;

	protected float _ExpTime;

	protected bool _IsAutoExp;

	protected string _AutoExpTempName;

	private bool _IsWithND;

	protected string _CaliTempName;

	protected CVImageFlipMode _FlipMode;

	protected string _AlgTempName;

	private CVOLED_Channel _Channel;

	private const string algParamType = "FindLed";

	private STNodeEditText<float> m_ctrl_exp;

	private STNodeEditText<string> m_ctrl_caliTemp;

	private STNodeEditText<string> m_ctrl_algTemp;

	[STNodeProperty("保存原图", "保存原图", true)]
	public ImgSaveBppMode ImgSaveMode
	{
		get
		{
			return _ImgSaveMode;
		}
		set
		{
			_ImgSaveMode = value;
			setImgValue();
			OnPropertyChanged();
		}
	}

	[STNodeProperty("图像名称", "图像名称", true)]
	public string ImgSaveName
	{
		get
		{
			return _ImgSaveName;
		}
		set
		{
			_ImgSaveName = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("平均次数", "平均次数", true)]
	public int AvgCount
	{
		get
		{
			return _AvgCount;
		}
		set
		{
			_AvgCount = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("增益", "增益", true)]
	public float Gain
	{
		get
		{
			return _Gain;
		}
		set
		{
			_Gain = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("曝光", "曝光时间", true)]
	public float ExpTime
	{
		get
		{
			return _ExpTime;
		}
		set
		{
			_ExpTime = value;
			m_ctrl_exp.Value = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("自动曝光", "自动曝光", true)]
	public bool IsAutoExp
	{
		get
		{
			return _IsAutoExp;
		}
		set
		{
			_IsAutoExp = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("曝光模板", "自动曝光模板", true)]
	public string AutoExpTempName
	{
		get
		{
			return _AutoExpTempName;
		}
		set
		{
			_AutoExpTempName = value;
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
			OnPropertyChanged();
		}
	}

	[STNodeProperty("校正模板", "校正模板", true)]
	[PropertyEditorType(typeof(CalibrationTemplatePropertiesEditor))]
	public string CaliTempName
	{
		get
		{
			return _CaliTempName;
		}
		set
		{
			_CaliTempName = value;
			m_ctrl_caliTemp.Value = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("图像翻转", "图像翻转", true)]
	public CVImageFlipMode FlipMode
	{
		get
		{
			return _FlipMode;
		}
		set
		{
			_FlipMode = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("定位模板", "定位模板", true)]
	[PropertyEditorType(typeof(LedCheck2TemplatePropertiesEditor))]
	public string AlgTempName
	{
		get
		{
			return _AlgTempName;
		}
		set
		{
			_AlgTempName = value;
			setAOIValue();
			OnPropertyChanged();
		}
	}

	[STNodeProperty("通道", "通道", true)]
	public CVOLED_Channel Channel
	{
		get
		{
			return _Channel;
		}
		set
		{
			_Channel = value;
			OnPropertyChanged();
		}
	}

	public AOILocatePixelsCameraNode()
		: base("AOILocatePixels", "Camera", "SVR.Camera.Default", "DEV.Camera.Default")
	{
		operatorCode = "GetDataAndAlgorithm";
		_FlipMode = CVImageFlipMode.None;
		_ImgSaveMode = ImgSaveBppMode.Bit16;
		_Channel = CVOLED_Channel.GREEN;
		_ExpTime = 100f;
		_Gain = 10f;
		_CaliTempName = "";
		_AutoExpTempName = "";
		_IsAutoExp = false;
		_IsWithND = false;
		_ImgSaveName = "";
		_AlgTempName = "";
		_AvgCount = 1;
		base.Height += 50;
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		m_ctrl_exp = CreateControl(typeof(STNodeEditText<float>), m_custom_item, "曝光:", _ExpTime);
		Rectangle custom_item = m_custom_item;
		custom_item.Y += 25;
		m_ctrl_caliTemp = CreateControl(typeof(STNodeEditText<string>), custom_item, "校正模板:", _CaliTempName);
		custom_item.Y += 25;
		m_ctrl_algTemp = CreateControl(typeof(STNodeEditText<string>), custom_item, "定位模板:", _AlgTempName);
	}

	private void setImgValue()
	{
	}

	private void setAOIValue()
	{
		m_ctrl_algTemp.Value = GetAlgTempDis();
	}

	private string GetAlgTempDis()
	{
		return $"{_AlgTempName}";
	}

	private string GetImgTempDis()
	{
		return $"{_ImgSaveMode.ToString()}:{_FlipMode.ToString()}";
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		return new CVAOIBVLocCameraParam(_ImgSaveName, _FlipMode, _AvgCount, _Gain, new float[1] { _ExpTime }, _IsWithND, _IsAutoExp, _AutoExpTempName, _CaliTempName, "FindLed", _AlgTempName, _Channel, (int)_ImgSaveMode);
	}

	protected override int GetMaxDelay()
	{
		return base.GetMaxDelay() + (int)_ExpTime;
	}
}
