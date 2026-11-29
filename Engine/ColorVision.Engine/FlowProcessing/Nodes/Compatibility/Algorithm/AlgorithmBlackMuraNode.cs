#nullable disable
using ColorVision.Engine.PropertyEditor;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Node.Algorithm;

[STNode("Algorithm", CategoryOrder = 320)]
[System.Obsolete("Retired BlackMura flow node retained for loading existing flows.")]
[STNodeSerializationModel("FlowEngineLib.dll|FlowEngineLib.Node.Algorithm.AlgorithmBlackMuraNode")]
public class AlgorithmBlackMuraNode : CVBaseServerNode
{
	private string _OIndex;

	private string _SavePOITempName;

	[STNodeProperty("参数模板", "参数模板", true)]
	[System.ComponentModel.PropertyEditorTypeAttribute(typeof(BlackMuraTemplatePropertiesEditor))]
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

	[STNodeProperty("POI保存模板", "POI保存模板", true)]
	[System.ComponentModel.PropertyEditorTypeAttribute(typeof(PoiTemplatePropertiesEditor))]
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

	public AlgorithmBlackMuraNode()
		: base("BlackMura算法", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
	{
		operatorCode = "BlackMura.Caculate";
		_OIndex = "[0,1,2,3]";
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		CreateTempControl(m_custom_item);
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		int[] oIndex = null;
		if (!string.IsNullOrEmpty(_OIndex))
		{
			oIndex = JsonConvert.DeserializeObject<int[]>(_OIndex);
		}
		BlackMuraParam blackMuraParam = new BlackMuraParam(_SavePOITempName, oIndex);
		BuildImageParam(blackMuraParam);
		getPreStepParam(start, blackMuraParam);
		blackMuraParam.SMUData = GetSMUResult(start);
		return blackMuraParam;
	}

	private void setOIndex(string value)
	{
		if (IsValidOIndex(value))
		{
			_OIndex = value;
		}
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
}
