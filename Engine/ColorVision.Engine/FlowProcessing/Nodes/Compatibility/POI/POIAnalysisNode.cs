#nullable disable
using ColorVision.Engine.PropertyEditor;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib.Node.POI;

[STNode("关注点", CategoryOrder = 310)]
[System.Obsolete("Hidden from the node catalog; retained for existing flows and built-in presets.")]
[STNodeSerializationModel("FlowEngineLib.dll|FlowEngineLib.Node.POI.POIAnalysisNode")]
public class POIAnalysisNode : CVBaseServerNode
{
	[STNodeProperty("参数模板", "参数模板", true)]
	[System.ComponentModel.PropertyEditorTypeAttribute(typeof(PoiAnalysisTemplatePropertiesEditor))]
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

	public POIAnalysisNode()
		: base("关注点分析", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
	{
		operatorCode = "PoiAnalysis";
	}

	protected override void OnCreate()
	{
		base.OnCreate();
		CreateTempControl(m_custom_item);
	}

	protected override object getBaseEventData(CVStartCFC start)
	{
		PoiAnalysisParam poiAnalysisParam = new PoiAnalysisParam();
		getPreStepParam(start, poiAnalysisParam);
		BuildTemp(poiAnalysisParam);
		return poiAnalysisParam;
	}
}
