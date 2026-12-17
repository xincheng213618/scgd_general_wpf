#nullable disable
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Templates.POI;
using FlowEngineLib.Base;
using FlowEngineLib.Node.POI;
using ST.Library.UI.NodeEditor;
using System.Linq;

namespace FlowEngineLib;

[STNode("关注点", CategoryOrder = 310)]
[STNodeSerializationModel("FlowEngineLib.dll|FlowEngineLib.BuildPOINode")]
[FlowNodeDocumentation("使用布点 ROI 和 POI 模板(Re) 重映射时，可直接在本地布点，无需先保存图像。",
    Notes = "本地有两套模板、选择数据库输出且不另存模板时复用关注点布点(Re)。其他情况继续由算法服务处理。")]
public class BuildPOINode : CVBaseServerNode
{
	private bool UsesLocalRemapping => BuildType == POIBuildType.ReMapping && POIOutput == POIStorageModel.Db
		&& !string.IsNullOrWhiteSpace(LayoutROITemplate) && !string.IsNullOrWhiteSpace(RePOITemplateName)
		&& string.IsNullOrWhiteSpace(SavePOITempName)
		&& TemplatePoi.Params.Any(item => item.Key == LayoutROITemplate)
		&& TemplatePoi.Params.Any(item => item.Key == RePOITemplateName);

	public override bool RequiresRemoteService => !UsesLocalRemapping;

	protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request)
	{
		if (!UsesLocalRemapping) return null;
		var data = (BuildPOIData)request.Data;
		return new LocalBuildPoiNode
		{
			LayoutROITemplateName = data.POITemplateParam.Name,
			RePOITemplateName = data.RePOITemplateParam.Name,
			PointNamePrefix = data.PrefixName
		}.CreateCompatibilityExecution(request, null);
	}

	private string _RePOITemplateName;

	private string _LayoutROITemplate;

	private POIBuildType _BuildType;

	private string _PrefixName;

	private POIPointTypes _POIType;

	private int _POIHeight;

	private int _POIWidth;

	private string _CAD_PosFileName;

	private POIStorageModel _POIOutput;

	private string _OutputFileName;

	private string _SavePOITempName;

	private int _BufferLen;

	private STNodeEditText<POIBuildType> m_ctrl_type;

	private STNodeEditText<string> m_ctrl_poi_type;

	private STNodeEditText<string> m_ctrl_out;

	[STNodeProperty("参数模板", "参数模板", true)]
	public string TemplateName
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

	[STNodeProperty("POI模板(Re)", "POI模板(ReMapping)", true)]
	[System.ComponentModel.PropertyEditorTypeAttribute(typeof(PoiTemplatePropertiesEditor))]
	public string RePOITemplateName
	{
		get
		{
			return _RePOITemplateName;
		}
		set
		{
			_RePOITemplateName = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("布点ROI", "布点ROI(区域)", true)]
	[System.ComponentModel.PropertyEditorTypeAttribute(typeof(PoiTemplatePropertiesEditor))]
	public string LayoutROITemplate
	{
		get
		{
			return _LayoutROITemplate;
		}
		set
		{
			_LayoutROITemplate = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("布点类型", "布点类型", true)]
	public POIBuildType BuildType
	{
		get
		{
			return _BuildType;
		}
		set
		{
			_BuildType = value;
			setBuildType();
			OnPropertyChanged();
		}
	}

	[STNodeProperty("名称前缀", "名称前缀", true)]
	public string PrefixName
	{
		get
		{
			return _PrefixName;
		}
		set
		{
			_PrefixName = value;
			setOutputPre();
			OnPropertyChanged();
		}
	}

	[STNodeProperty("POI类型", "POI类型", true)]
	public POIPointTypes POIType
	{
		get
		{
			return _POIType;
		}
		set
		{
			setPOIType(value);
			OnPropertyChanged();
		}
	}

	[STNodeProperty("POI高度", "POI高度", true)]
	public int POIHeight
	{
		get
		{
			return _POIHeight;
		}
		set
		{
			setHeight(value, syncWid: true);
			OnPropertyChanged();
		}
	}

	[STNodeProperty("POI宽度", "POI宽度", true)]
	public int POIWidth
	{
		get
		{
			return _POIWidth;
		}
		set
		{
			setWidth(value, syncHei: true);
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

	[STNodeProperty("CAD文件", "CAD文件", true)]
	[System.ComponentModel.PropertyEditorType(typeof(System.ComponentModel.TextSelectFilePropertiesEditor))]
	public string CAD_PosFileName
	{
		get
		{
			return _CAD_PosFileName;
		}
		set
		{
			_CAD_PosFileName = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("输出类别", "输出类别", true)]
	public POIStorageModel POIOutput
	{
		get
		{
			return _POIOutput;
		}
		set
		{
			_POIOutput = value;
			setOutputPre();
			OnPropertyChanged();
		}
	}

	[STNodeProperty("输出文件", "输出文件", true)]
	public string OutputFileName
	{
		get
		{
			return _OutputFileName;
		}
		set
		{
			_OutputFileName = value;
			OnPropertyChanged();
		}
	}

	[STNodeProperty("输出POI模板", "输出POI模板", true)]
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

	private void setPOIType(POIPointTypes value)
	{
		_POIType = value;
		setTypeSize();
	}

	public BuildPOINode()
		: base("关注点布点", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
	{
		operatorCode = "BuildPOI";
		_LayoutROITemplate = "";
		_RePOITemplateName = "";
		_POIWidth = 0;
		_POIHeight = 0;
		_POIType = POIPointTypes.None;
		_ImgFileName = "";
		_BuildType = POIBuildType.Common;
		_OutputFileName = "pos.csv";
		_BufferLen = 1024;
		base.Height += 75;
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		m_ctrl_type = CreateControl(typeof(STNodeEditText<POIBuildType>), m_custom_item, "类别:", _BuildType);
		m_custom_item.Y += 25;
		m_ctrl_temp = CreateStringControl(m_custom_item, "模板:", base.TempDisName);
		m_custom_item.Y += 25;
		m_ctrl_poi_type = CreateStringControl(m_custom_item, "点类型:", getTypeSize());
		m_custom_item.Y += 25;
		m_ctrl_out = CreateStringControl(m_custom_item, "P/O:", getOutputPre());
	}

	private void setBuildType()
	{
		m_ctrl_type.Value = _BuildType;
	}

	private void setOutputPre()
	{
		m_ctrl_out.Value = getOutputPre();
	}

	private string getOutputPre()
	{
		return $"{_PrefixName}/{_POIOutput.ToString()}";
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		return buildCommonParam(start);
	}

	private object buildCommonParam(CVStartCFC start)
	{
		BuildPOIData buildPOIData = null;
		POITypeData poiData = new POITypeData
		{
			PointType = _POIType,
			Width = _POIWidth,
			Height = _POIHeight
		};
		buildPOIData = _BuildType switch
		{
			POIBuildType.Common => new BuildPOIData(_POIOutput, _OutputFileName, _PrefixName, _BuildType, poiData, _SavePOITempName, _LayoutROITemplate, _BufferLen), 
			POIBuildType.CADMapping => new BuildPOIData(new CADMappingParam(_CAD_PosFileName), _POIOutput, _OutputFileName, _PrefixName, _BuildType, poiData, _SavePOITempName, _LayoutROITemplate, _BufferLen), 
			POIBuildType.ReMapping => new BuildPOIData(_POIOutput, _OutputFileName, _PrefixName, _BuildType, _RePOITemplateName, poiData, _SavePOITempName, _LayoutROITemplate, _BufferLen), 
			_ => new BuildPOIData(_POIOutput, _OutputFileName, _PrefixName, _BuildType, poiData, _SavePOITempName, _LayoutROITemplate, _BufferLen), 
		};
		if (buildPOIData != null)
		{
			BuildImageParam(buildPOIData);
			getPreStepParam(start, buildPOIData);
		}
		return buildPOIData;
	}

	private void setTypeSize()
	{
		m_ctrl_poi_type.Value = getTypeSize();
	}

	private string getTypeSize()
	{
		string result = string.Empty;
		switch (_POIType)
		{
		case POIPointTypes.None:
		case POIPointTypes.SolidPoint_KB:
		case POIPointTypes.SolidPoint:
			result = _POIType.ToString();
			break;
		case POIPointTypes.Circle:
		case POIPointTypes.Rect:
			result = $"{_POIType.ToString()}[{_POIWidth}x{_POIHeight}]";
			break;
		}
		return result;
	}

	private void setHeight(int value, bool syncWid)
	{
		if (value % 2 == 0)
		{
			_POIHeight = value;
		}
		else
		{
			_POIHeight = value + 1;
		}
		setTypeSize();
		if (syncWid && _POIType == POIPointTypes.Circle)
		{
			setWidth(_POIHeight, syncHei: false);
		}
	}

	private void setWidth(int value, bool syncHei)
	{
		if (value % 2 == 0)
		{
			_POIWidth = value;
		}
		else
		{
			_POIWidth = value + 1;
		}
		setTypeSize();
		if (syncHei && _POIType == POIPointTypes.Circle)
		{
			setHeight(_POIWidth, syncWid: false);
		}
	}
}
