using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Camera;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Node.POI;
using FlowEngineLib.Start;
using Newtonsoft.Json;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static ColorVision.Engine.FlowProcessing.Nodes.LocalDeviceFlowNodeBase;

namespace ColorVision.Engine.Templates.Flow;

public sealed record FlowPresetStage(string Type, string Name, float? ExposureMs = null)
{
    [JsonProperty]
    internal int? Row { get; init; }
}
public sealed record FlowTemplatePreset(TemplateCreatePreset Source, string Start, IReadOnlyList<FlowPresetStage> Stages, IReadOnlyList<string> Setup)
{
    internal IReadOnlyList<FlowPresetLink>? Links { get; init; }
}

internal sealed record FlowPresetLink(string From, string Output, string To, string Input);

/// <summary>Builds actual connected canvases from a small, release-owned node vocabulary.</summary>
public static class FlowTemplatePresets
{
    public static IReadOnlyList<FlowTemplatePreset> All => BuiltInTemplateCatalog.Read("flow").Select(Read).ToArray();

    public static FlowTemplatePreset? Find(string id) => All.FirstOrDefault(preset => preset.Source.Id == id);

    private static FlowTemplatePreset Read(BuiltInTemplatePreset preset)
    {
        var payload = JsonConvert.DeserializeObject<FlowRecipe>(preset.PayloadJson);
        if (payload?.Version != 1 || payload.Kind != "flow-recipe" || payload.Start is not ("manual" or "mqtt") || payload.Stages == null || payload.Setup == null ||
            payload.Stages.Count is < 1 or > 12 || payload.Stages.Any(stage => stage == null || string.IsNullOrWhiteSpace(stage.Name) || stage.Name is "开始" or "结束" || stage.Row is < 0 or > 5) ||
            payload.Stages.Select(stage => stage.Name).Distinct(StringComparer.Ordinal).Count() != payload.Stages.Count ||
            payload.Setup.Any(string.IsNullOrWhiteSpace) || payload.Links?.Any(link => link == null) == true)
            throw new InvalidDataException($"基础流程“{preset.Source.Title}”格式不兼容。");
        if (payload.Stages.Any(stage => stage.Type is "analysis" or "lv-camera" or "build-poi" or "ai-distortion" or "ai-mtf-roi") && payload.Start != "mqtt")
            throw new InvalidDataException("服务端流程需要 MQTT 开始节点。");
        return new(preset.Source, payload.Start, payload.Stages.AsReadOnly(), payload.Setup.AsReadOnly()) { Links = payload.Links?.AsReadOnly() };
    }

    internal static FlowParam CreateDraft(FlowTemplatePreset preset)
    {
        var nodes = new List<STNode>();
        string[] names = ["开始", .. preset.Stages.Select(stage => stage.Name), "结束"];
        try
        {
            nodes.Add(new MQTTStartNode { Server = MQTTControl.Host, Port = MQTTControl.Port, DeviceCode = string.Empty });
            foreach (var stage in preset.Stages) nodes.Add(CreateNode(stage));
            nodes.Add(new CVEndNode { DeviceCode = string.Empty });
            for (int index = 0; index < nodes.Count; index++)
            {
                var node = nodes[index];
                // No live canvas or connected options are used while preparing the example.
                // In particular, connection events cannot subscribe services or send messages.
                node.Create();
                // Match right-click creation, keeping the recipe defaults if no valid camera settings are available.
                CameraNodeCreationDefaults.InitializeFromCurrentCamera(node);
                // These service nodes use NodeName for routing, so the recipe stage name is only a lookup key.
                if (node is not (LVCameraNode or BuildPOINode or AlgorithmNode or Algorithm2InNode))
                    ((CVCommonNode)node).NodeName = names[index];
                if (node is AlgorithmNode algorithm)
                {
                    AlgorithmType selected = AlgorithmObjType.instance.algorithmType;
                    try { algorithm.Algorithm = AlgorithmType.畸变; }
                    finally { AlgorithmObjType.instance.algorithmType = selected; }
                }
                bool sequentialLayout = preset.Links == null && nodes.Count > 4;
                int row = sequentialLayout ? index / 3 : 0;
                int column = sequentialLayout ? (row % 2 == 0 ? index % 3 : 2 - index % 3) : index;
                if (index > 0 && index < nodes.Count - 1 && preset.Stages[index - 1].Row is int stageRow)
                    row = stageRow;
                node.Left = 30 + 220 * column;
                node.Top = 30 + 150 * row;
            }
            var connections = ConnectPreset(preset, nodes, names);
            SugiyamaLayout.AlignTerminalPorts(nodes, connections);
            using var stream = new MemoryStream();
            STNodeCanvasWriter.Write(stream, nodes, connections, 0, 0, 1);
            byte[] bytes = stream.ToArray();
            FlowPackageStnValidator.ValidateAndDecompress(bytes);
            return new FlowParam { Id = -1, Name = preset.Source.Title, DataBase64 = Convert.ToBase64String(bytes), CreationPreset = preset };
        }
        finally
        {
            foreach (var disposable in nodes.OfType<IDisposable>()) disposable.Dispose();
        }
    }

    private static ConnectionInfo[] ConnectPreset(FlowTemplatePreset preset, List<STNode> nodes, string[] names)
    {
        if (preset.Links == null)
            return Enumerable.Range(1, nodes.Count - 1).Select(index => new ConnectionInfo
            {
                Output = nodes[index - 1].GetAllOutputOptions()[0],
                Input = nodes[index].GetAllInputOptions()[0]
            }).ToArray();

        var connections = new List<ConnectionInfo>();
        foreach (FlowPresetLink link in preset.Links)
        {
            int from = Array.IndexOf(names, link.From);
            int to = Array.IndexOf(names, link.To);
            if (from < 0 || to <= from)
                throw new InvalidDataException($"基础流程“{preset.Source.Title}”包含无效的连接。");
            STNodeOption? output = nodes[from].GetAllOutputOptions().SingleOrDefault(port => port.Text == link.Output);
            STNodeOption? input = nodes[to].GetAllInputOptions().SingleOrDefault(port => port.Text == link.Input);
            if (output == null || input == null || !input.DataType.IsAssignableFrom(output.DataType) ||
                connections.Any(edge => edge.Input == input || (output.IsSingle && edge.Output == output)))
                throw new InvalidDataException($"基础流程“{preset.Source.Title}”包含无效的端口连接。");
            connections.Add(new ConnectionInfo { Output = output, Input = input });
        }
        if (nodes.Skip(1).Any(node => connections.All(edge => edge.Input.Owner != node)) ||
            nodes.Take(nodes.Count - 1).Any(node => connections.All(edge => edge.Output.Owner != node)))
            throw new InvalidDataException($"基础流程“{preset.Source.Title}”包含未连接的节点。");
        return connections.ToArray();
    }

    private static STNode CreateNode(FlowPresetStage stage)
    {
        if (stage.ExposureMs != null && (stage.Type != "camera" || !float.IsFinite(stage.ExposureMs.Value) || stage.ExposureMs <= 0 || stage.ExposureMs > 60000))
            throw new InvalidDataException("基础流程曝光参数无效。");
        // No reflection-based type loading or arbitrary property assignment from the catalog.
        return stage.Type switch
        {
            "camera" => new LocalCameraNode { CalibTempName = string.Empty, ExpTime = stage.ExposureMs ?? 15.67f, Gain = 0, AvgCount = 1, IsAutoExp = false },
            "image" => new TestMessageBoxNode { ImageFileUrl = string.Empty },
            "poi" => new LocalPoiNode { POITempName = string.Empty },
            "analysis" => new POIAnalysisNode { DeviceCode = GetFirstAvailableDeviceCode<DeviceAlgorithm>(), TempName = string.Empty, ContinueOnFail = false },
            "mtf" => new LocalMtfNode { ResultName = "MTF", ResultDirectory = string.Empty },
            "luminous" => new LocalFindLuminousAreaNode { SavePOITempName = string.Empty },
            "sensor" => new LocalSensorNode { TemplateName = string.Empty },
            "lv-camera" => new LVCameraNode { DeviceCode = GetFirstAvailableDeviceCode<DeviceCamera>() },
            "build-poi" => new BuildPOINode { DeviceCode = GetFirstAvailableDeviceCode<DeviceAlgorithm>() },
            "ai-distortion" => new AlgorithmNode { DeviceCode = GetFirstAvailableDeviceCode<DeviceAlgorithm>() },
            "ai-mtf-roi" => new Algorithm2InNode { DeviceCode = GetFirstAvailableDeviceCode<DeviceAlgorithm>() },
            _ => throw new InvalidDataException($"不支持的基础流程步骤：{stage.Type}")
        };
    }

    private sealed record FlowRecipe(int Version, string Kind, string Start, List<FlowPresetStage> Stages, List<string> Setup, List<FlowPresetLink>? Links = null);
}
