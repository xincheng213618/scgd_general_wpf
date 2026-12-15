#nullable disable
using System.ComponentModel;
using System.Collections.Generic;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Local;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using ST.Library.UI;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib;

[STNode("传感器", CategoryOrder = 700)]
[STNodeSerializationModel("FlowEngineLib.dll|FlowEngineLib.CamMotorNode")]
[FlowNodeDocumentation("Flow_CamMotor_Summary", Usage = "Flow_CamMotor_Usage",
	Processing = "Flow_CamMotor_Processing", Notes = "Flow_CamMotor_Notes")]
public class CamMotorNode : CVBaseServerNode, ILocalFocusNode
{
	[Browsable(false), JsonIgnore]
	public override bool RequiresRemoteService => false;

	protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => LocalCameraMotorExecution.Create(request, AutoFocusJson);

	private CamMotorRunType _RunType;

	private bool _bAbs;

	private int _Pos;

	private float _Aperture;

	private string autoFocusJson = string.Empty;

	[PropertyEditorType(typeof(CamMotorCommandPropertiesEditor))]
	[STNodeProperty("命令", "Flow_CamMotor_Summary", true)]
	public CamMotorRunType RunType
	{
		get
		{
			return _RunType;
		}
		set
		{
			_RunType = value;
			OnPropertyChanged();
			OnPropertyChanged(nameof(ShowFocusParameters));
			Invalidate();
		}
	}

	[PropertyVisibility(nameof(RunType), CamMotorRunType.焦距)]
	[STNodeProperty("绝对位置", "Flow_CamMotor_PositionHint", true)]
	public bool IsAbs
	{
		get
		{
			return _bAbs;
		}
		set
		{
			_bAbs = value;
			OnPropertyChanged();
			Invalidate();
		}
	}

	[PropertyVisibility(nameof(RunType), CamMotorRunType.焦距)]
	[STNodeProperty("Flow_CamMotor_Position", "Flow_CamMotor_PositionHint", true)]
	public int Position
	{
		get
		{
			return _Pos;
		}
		set
		{
			_Pos = value;
			OnPropertyChanged();
			Invalidate();
		}
	}

	[PropertyVisibility(nameof(RunType), CamMotorRunType.光圈)]
	[STNodeProperty("光圈", "光圈", true)]
	public float Aperture
	{
		get
		{
			return _Aperture;
		}
		set
		{
			_Aperture = value;
			OnPropertyChanged();
			Invalidate();
		}
	}

	[Browsable(false), STNodeProperty("自动对焦模板", "", false, true)]
	public string AutoFocusTemp { get; set; } = string.Empty;

	string ILocalFocusNode.LegacyFocusName { get => AutoFocusTemp; set => AutoFocusTemp = value ?? string.Empty; }

	[Browsable(false), JsonIgnore]
	public bool ShowFocusParameters => RunType == CamMotorRunType.自动对焦;

	[PropertyVisibility(nameof(ShowFocusParameters))]
	[PropertyEditorType(typeof(LocalAutoFocusPropertiesEditor))]
	[STNodeProperty("Focus_Edit_Title", "Flow_LocalCamera_FocusTemplateHint", true)]
	public string AutoFocusJson
	{
		get => autoFocusJson;
		set
		{
			autoFocusJson = value ?? string.Empty;
			if (!string.IsNullOrEmpty(autoFocusJson)) AutoFocusTemp = string.Empty;
			OnPropertyChanged();
		}
	}

	public override void OnLoadNode(Dictionary<string, byte[]> data)
	{
		base.OnLoadNode(data);
		if (ShowFocusParameters) LocalFlowFocus.Import(this);
	}

	protected override void OnSaveNode(Dictionary<string, byte[]> data)
	{
		base.OnSaveNode(data);
		// An empty local override has the same meaning as a missing key in a legacy canvas.
		if (string.IsNullOrEmpty(AutoFocusJson)) data.Remove(nameof(AutoFocusJson));
	}

	public CamMotorNode()
		: base("电机[相机]", "Camera", "SVR.Camera.Default", "DEV.Camera.Default")
	{
		operatorCode = "Move";
		_bAbs = true;
	}

	// Old canvases store the enum name “焦距”. Only this camera node's display text changes.
	internal static string GetCommandLabel(CamMotorRunType command) =>
		Lang.Get(command == CamMotorRunType.焦距 ? "Flow_CamMotor_Position" : command.ToString());

	protected override string GetCompactSummaryValue() => RunType switch
	{
		CamMotorRunType.焦距 when !IsAbs => $"{Lang.Get("Flow_CamMotor_Offset")} {Position}",
		CamMotorRunType.焦距 => $"{GetCommandLabel(RunType)} {Position}",
		CamMotorRunType.光圈 => $"{GetCommandLabel(RunType)} {Aperture}",
		_ => GetCommandLabel(RunType)
	};

	protected override object getBaseEventData(CVStartCFC start)
	{
		object result = null;
		switch (_RunType)
		{
		case CamMotorRunType.焦距:
			operatorCode = "Move";
			result = new FocusPosData(_Pos, _bAbs);
			break;
		case CamMotorRunType.光圈:
			operatorCode = "MoveDiaphragm";
			result = new FocusApertureData(_Aperture);
			break;
		case CamMotorRunType.自动对焦:
			operatorCode = "AutoFocus";
			LocalFlowFocus.Import(this);
			result = new AutoFocusData(AutoFocusTemp);
			break;
		}
		return result;
	}
}
