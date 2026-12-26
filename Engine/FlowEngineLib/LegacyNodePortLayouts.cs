#pragma warning disable CA2255
using System.Linq;
using System.Runtime.CompilerServices;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib;

// Fixed CVBaseServerNode / CVBaseServerNodeHub layouts predating saved
// port metadata. These describe wires only, never a replacement algorithm.
internal static class LegacyNodePortLayouts
{
    [ModuleInitializer]
    internal static void Register()
    {
        RegisterServer("Node.Algorithm.AlgComplianceMathNode", "合规算法", "IN");
        RegisterServer("Node.Algorithm.AlgComplianceContrastNode", "对比度", "IN_1", "IN_2");
        RegisterServer("Node.Algorithm.AlgComplianceJudgmentNode", "合规判定", "IN");
        RegisterServer("Node.POI.BuildPOI2Node", "关注点布点2", "IN_IMG", "IN_CAD");
        RegisterServer("Node.POI.POIAnalysisAndSMUNode", "关注点分析_SMU", "IN_POI", "IN_SMU");
        RegisterServer("Node.Algorithm.AlgorithmCaliNode", "色差校正", "IN");
        RegisterServer("Node.Algorithm.TPAlgorithmNode", "第三方算法", "IN");
        RegisterServer("Node.Algorithm.TPAlgorithm2Node", "第三方算法2", "IN_1", "IN_2");
        RegisterServer("Node.OLED.AlgorithmCompoundImgNode", "图像拼接", "IN_IMG1", "IN_IMG2");
        RegisterServer("RealCommonSensorNode", "通用传感器-指令", "IN");
    }

    private static void RegisterServer(string name, string title, params string[] inputs)
    {
        var layout = new STNodePortLayout
        {
            Title = title,
            Inputs = inputs.Select(input => new STNodeSavedPort
                { Name = input, TypeName = typeof(CVStartCFC).FullName, IsSingle = true }).ToArray(),
            Outputs = new[] { new STNodeSavedPort { Name = "OUT", TypeName = typeof(CVStartCFC).FullName } }
        };
        STNodeTypeRegistry.RegisterLegacyPortLayout("FlowEngineLib.dll|FlowEngineLib." + name, layout, typeof(CVStartCFC));
        STNodeTypeRegistry.RegisterLegacyPortLayout("FlowEngineLib.dll|" + name[(name.LastIndexOf('.') + 1)..], layout, typeof(CVStartCFC));
    }
}
