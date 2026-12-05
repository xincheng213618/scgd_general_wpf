#nullable disable
using System.ComponentModel;
using ColorVision.Engine.PropertyEditor;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Node.Algorithm;

[STNode("Algorithm", CategoryOrder = 320)]
[System.Obsolete("Retained for loading existing AA flows. Use LocalFindLuminousAreaNode for new flows.")]
[STNodeSerializationModel("FlowEngineLib.dll|FlowEngineLib.Node.Algorithm.AlgorithmFindLightAreaNode")]
public class AlgorithmFindLightAreaNode : CVBaseServerNode
{
	private string _SavePOITempName;

	private int _BufferLen;

	private string _OIndex;

	private STNodeEditText<string> m_ctrl_oidx;

	[STNodeProperty("参数模板", "参数模板", true)]
	[PropertyEditorType(typeof(AaFindPointsTemplatePropertiesEditor))]
	public string TempName
	{
		get
		{
			return _TempName;
		}
		set
		{
			_TempName = value;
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

	[STNodeProperty("POI保存模板", "POI保存模板", true)]
	[PropertyEditorType(typeof(PoiTemplatePropertiesEditor))]
	public string SavePOITempName
	{
		get
		{
			return _SavePOITempName;
		}
		set
		{
			_SavePOITempName = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("缓存大小", "缓存大小", true)]
	public int BufferLen
	{
		get
		{
			return _BufferLen;
		}
		set
		{
			_BufferLen = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("角点顺序", "角点顺序", true)]
	public string OIndex
	{
		get
		{
			return _OIndex;
		}
		set
		{
			setOIndex(value);
			OnPropertyChanged();
		}
	}

	private void setOIndex(string value)
	{
		if (IsValidOIndex(value))
		{
			_OIndex = value;
			m_ctrl_oidx.Value = value;
		}
	}

	public AlgorithmFindLightAreaNode()
		: base("发光区定位", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
	{
		operatorCode = "FindLightArea";
		_SavePOITempName = "";
		_OIndex = "[0,1,2,3]";
		_BufferLen = 1024;
		base.Height += 25;
	}

	private bool IsValidOIndex(string value)
	{
		int[] array = JsonConvert.DeserializeObject<int[]>(value);
		if (array != null && array.Length == 4 && IsOIndexInRange(array))
		{
			return true;
		}
		return false;
	}

	private bool IsOIndexInRange(int[] oIndex)
	{
		for (int i = 0; i < oIndex.Length; i++)
		{
			if (oIndex[i] < 0 || oIndex[i] > 3)
			{
				return false;
			}
		}
		return true;
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		CreateTempControl(m_custom_item);
		m_custom_item.Y += 25;
		m_ctrl_oidx = CreateStringControl(m_custom_item, "角点顺序:", _OIndex);
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		int[] oIndex = null;
		if (!string.IsNullOrEmpty(_OIndex))
		{
			oIndex = JsonConvert.DeserializeObject<int[]>(_OIndex);
		}
		FindLightAreaParam findLightAreaParam = new FindLightAreaParam(_SavePOITempName, oIndex);
		BuildImageParam(findLightAreaParam);
		getPreStepParam(start, findLightAreaParam);
		findLightAreaParam.BufferLen = _BufferLen;
		findLightAreaParam.SMUData = GetSMUResult(start);
		return findLightAreaParam;
	}
}
