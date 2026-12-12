using ColorVision.Engine.FlowProcessing.Nodes;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.Editor;

internal sealed record FlowListInput(int SourceNumber, STNode SourceNode, string SourceTitle,
    STNodeOption Output, STNodeOption Input)
{
    public string SourcePort => SourceNode is BaseStartNode start && ReferenceEquals(Output, start.m_op_start)
        ? "OUT_START" : Output.Text;

    public string TargetPort => Input.Text;
}

internal sealed record FlowListRow(int Number, STNode Node, string Title, string Summary,
    IReadOnlyList<FlowListInput> Inputs, IReadOnlyList<STNodeOption> InputPorts);

internal sealed record FlowListProjection(IReadOnlyList<FlowListRow> Rows, BaseStartNode? Start, CVEndNode? End, STNode? LastStep,
    bool IsLinear, bool SupportsLinearEditing, bool SupportsInputEditing, bool IsComplete, bool CanShowList,
    bool PreferListByDefault)
{
    private static readonly FlowListProjection Empty = new([], null, null, null,
        IsLinear: false, SupportsLinearEditing: false, SupportsInputEditing: false,
        IsComplete: false, CanShowList: true, PreferListByDefault: true);

    public static FlowListProjection Build(STNodeEditor editor, bool includeRows = true)
        => editor.Nodes.Count == 0 ? Empty : BuildGraph(editor, includeRows);

    private static FlowListProjection BuildGraph(STNodeEditor editor, bool includeRows)
    {
        STNode[] nodes = editor.Nodes.Cast<STNode>()
            .OrderBy(node => node is BaseStartNode ? 0 : node is CVEndNode ? 2 : 1)
            .ThenBy(node => node.Top)
            .ThenBy(node => node.Left)
            .ThenBy(node => node.Guid)
            .ToArray();
        ConnectionInfo[] links = editor.GetConnections();
        var incoming = links.ToLookup(link => link.Input.Owner);
        var outgoing = links.ToLookup(link => link.Output.Owner);
        STNode[] ordered = OrderNodes(nodes, incoming, outgoing, out bool hasUnorderedNodes);
        BaseStartNode[] starts = nodes.OfType<BaseStartNode>().ToArray();
        CVEndNode[] ends = nodes.OfType<CVEndNode>().ToArray();
        BaseStartNode? start = starts.Length == 1 ? starts[0] : null;
        CVEndNode? end = ends.Length == 1 ? ends[0] : null;
        STNode[] steps = ordered.Where(node => node is not BaseStartNode and not CVEndNode).ToArray();
        var inputs = steps.ToDictionary(node => node, node => TryGetPairedHubPorts(node, out var input, out _)
            ? [input]
            : node.GetAllInputOptions().Where(port => ReferenceEquals(port.Owner, node) && IsFlowPort(port)).ToArray());

        bool hasBoundaries = start != null && end != null;
        bool canShowList = (hasBoundaries || steps.Length <= 1)
            && starts.Length <= 1 && ends.Length <= 1 && !hasUnorderedNodes
            && (start == null || (IsEditableFlowPort(start.m_op_start) && !incoming[start].Any()
                && outgoing[start].All(link => ReferenceEquals(link.Output, start.m_op_start))))
            && (end == null || (IsEditableFlowPort(end.m_in_start) && !outgoing[end].Any()
                && incoming[end].All(link => ReferenceEquals(link.Input, end.m_in_start))))
            && links.All(link => IsFlowPort(link.Input) && IsFlowPort(link.Output))
            && HasSupportedFanOut(outgoing)
            && inputs.Values.Count(ports => ports.Length > 1) <= 1
            && nodes.All(HasOnlyLocalConnections)
            && steps.All(node => IsSupportedStep(node, inputs[node]));
        if (!canShowList)
        {
            return new FlowListProjection([], start, end, null, IsLinear: false, SupportsLinearEditing: false,
                SupportsInputEditing: false, IsComplete: false, CanShowList: false, PreferListByDefault: false);
        }

        bool isComplete = hasBoundaries && incoming[end!].Any() && outgoing[start!].Any()
            && steps.All(node => inputs[node].Length > 0 && inputs[node].All(port => port.ConnectionCount == 1)
                && outgoing[node].Any());
        bool isLinear = isComplete && links.Length == steps.Length + 1;
        bool preferListByDefault = isComplete || (steps.Length <= 1
            && outgoing.All(group => group.Count() <= 1) && incoming.All(group => group.Count() <= 1));

        // The graph toolbar needs list eligibility, but not each node's title, summary or port labels.
        return new FlowListProjection(includeRows ? BuildRows() : [], start, end, steps.LastOrDefault(), isLinear, isLinear && nodes.All(node => !node.LockOption),
            SupportsInputEditing: hasBoundaries, IsComplete: isComplete, CanShowList: true, PreferListByDefault: preferListByDefault);

        FlowListRow[] BuildRows()
        {
            STNode[] visibleSteps = steps.Where(node => node is not LogicalANDNode).ToArray();
            var stepNumbers = visibleSteps.Select((node, index) => (node, number: index + 1))
                .ToDictionary(step => step.node, step => step.number);
            var titles = nodes.ToDictionary(node => node, GetStepTitle);
            return visibleSteps.Select(CreateRow).ToArray();

            FlowListRow CreateRow(STNode node)
            {
                int number = stepNumbers[node];
                STNodeOption[] flowInputs = inputs[node];
                var sourcesByPort = incoming[node].ToLookup(link => link.Input);
                FlowListInput[] rowInputs = flowInputs.SelectMany(port => sourcesByPort[port]
                    .OrderBy(link => stepNumbers.GetValueOrDefault(link.Output.Owner))
                    .ThenBy(link => link.Output.Owner.Guid)
                    .ThenBy(link => link.Output.Text, StringComparer.Ordinal)
                    .Select(link =>
                    {
                        STNode source = link.Output.Owner;
                        int sourceNumber = stepNumbers.GetValueOrDefault(source);
                        return new FlowListInput(sourceNumber, source, titles[source], link.Output, port);
                    })).ToArray();
                return new FlowListRow(number, node, titles[node], GetSummary(node), rowInputs, flowInputs);
            }
        }

        bool HasOnlyLocalConnections(STNode node) => node.GetAllInputOptions().Concat(node.GetAllOutputOptions())
            .All(port => port.ConnectedOption.All(other => ReferenceEquals(other.Owner?.Owner, editor)));
    }

    private static bool HasSupportedFanOut(ILookup<STNode, ConnectionInfo> outgoing)
    {
        bool hasSplit = false;
        foreach (var group in outgoing)
        {
            int count = group.Count();
            if (count < 2)
                continue;
            if (count > 2 || hasSplit)
                return false;
            hasSplit = true;
        }
        return true;
    }

    private static STNode[] OrderNodes(STNode[] nodes, ILookup<STNode, ConnectionInfo> incoming,
        ILookup<STNode, ConnectionInfo> outgoing, out bool hasUnorderedNodes)
    {
        var pending = new PriorityQueue<int, int>();
        var indexByNode = new Dictionary<STNode, int>(nodes.Length);
        var inputCounts = new int[nodes.Length];
        for (int index = 0; index < nodes.Length; index++)
        {
            STNode node = nodes[index];
            indexByNode.Add(node, index);
            inputCounts[index] = incoming[node].Count();
            if (inputCounts[index] == 0)
                pending.Enqueue(index, index);
        }

        var ordered = new List<STNode>(nodes.Length);
        while (pending.TryDequeue(out int index, out _))
        {
            STNode node = nodes[index];
            ordered.Add(node);
            foreach (ConnectionInfo edge in outgoing[node])
            {
                int targetIndex = indexByNode[edge.Input.Owner];
                if (--inputCounts[targetIndex] == 0)
                    pending.Enqueue(targetIndex, targetIndex);
            }
        }

        hasUnorderedNodes = ordered.Count != nodes.Length;
        return ordered.ToArray();
    }

    private static bool IsFlowPort(STNodeOption port) => port.DataType == typeof(CVStartCFC);

    private static bool IsEditableFlowPort(STNodeOption? port) => port != null && port.GetType() == typeof(STNodeOption) && IsFlowPort(port);

    internal static bool TryGetPairedHubPorts(STNode node, out STNodeOption input, out STNodeOption output)
    {
        input = output = STNodeOption.Empty;
        if (node is not (CVCommonNode { RepeatRegionId.Length: 0 } and ISTNodeHub))
            return false;

        STNodeOption[] inputs = node.GetAllInputOptions();
        STNodeOption[] outputs = node.GetAllOutputOptions();
        if (inputs.Length == 0 || inputs.Length != outputs.Length)
            return false;

        int flowIndex = -1;
        for (int i = 0; i < inputs.Length; i++)
        {
            STNodeOption candidateInput = inputs[i];
            STNodeOption candidateOutput = outputs[i];
            if (candidateInput is not STNodeHubOption { IsSingle: true } || candidateOutput is not STNodeHubOption
                || candidateInput.DataType != candidateOutput.DataType)
                return false;

            if (candidateInput.DataType == typeof(object) && candidateInput.ConnectionCount == 0 && candidateOutput.ConnectionCount == 0)
                continue;
            if (flowIndex >= 0 || !IsFlowPort(candidateInput))
                return false;

            flowIndex = i;
        }

        // A new Timer has one unused pair. A wired Timer has one flow pair and an unused spare.
        input = inputs[Math.Max(0, flowIndex)];
        output = outputs[Math.Max(0, flowIndex)];
        return true;
    }

    private static bool IsSupportedStep(STNode node, STNodeOption[] flowInputs)
    {
        if (node is CVCommonNode and ISTNodeHub)
            return TryGetPairedHubPorts(node, out _, out _);

        STNodeOption[] flowOutputs = node.GetAllOutputOptions().Where(IsFlowPort).Take(2).ToArray();
        if (flowOutputs.Length != 1 || !IsEditableFlowPort(flowOutputs[0]))
            return false;

        // Logical AND displays a single dot but maintains one typed input per incoming edge.
        // Its untyped spare is for graph wiring and does not add a dependency.
        if (node is LogicalANDNode)
            return flowInputs.Length <= 2 && flowInputs.All(port => port is STNodeHubOption { IsSingle: true, ConnectionCount: 1 });

        if (node is not CVCommonNode common || node is LoopNode or LoopNextNode or AnyPathMergeNode
            || !string.IsNullOrEmpty(common.RepeatRegionId))
            return false;

        for (Type? type = node.GetType(); type != null; type = type.BaseType)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(CVBaseLoopServerNode<>))
                return false;
        }
        return flowInputs.Length is 1 or 2 && flowInputs.All(port => IsEditableFlowPort(port) && port.IsSingle && port.ConnectionCount <= 1);
    }

    internal static string GetStepTitle(STNode node) => (node, node.OnGetDrawTitle()) switch
    {
        (LVCameraNode, "L/BV相机" or "L/BV 相机") => EngineLocalization.Get("相机取图"),
        (BuildPOINode, "关注点布点") => EngineLocalization.Get("生成关注点"),
        (Algorithm2InNode { Algorithm: Algorithm2Type.MTF }, "AI算法2") => EngineLocalization.Get("测量 MTF"),
        (Algorithm2InNode { Algorithm: Algorithm2Type.SFR }, "AI算法2") => EngineLocalization.Get("测量 SFR"),
        (CVCommonNode and ISTNodeHub, "Timer") => EngineLocalization.Get("Timer"),
        (_, var title) => title ?? node.GetType().Name
    };

    private static string GetSummary(STNode node)
    {
        return node switch
        {
            BaseCameraNode camera => $"{EngineLocalization.Get("曝光")} {camera.ExpTime:0.###} ms",
            LocalCameraNode camera => $"{EngineLocalization.Get("曝光")} {camera.ExpTime:0.###} ms",
            CVCameraNode camera => $"{EngineLocalization.Get("曝光")} R {camera.TempR:0.###} / G {camera.TempG:0.###} / B {camera.TempB:0.###} ms",
            CVCommonNode common => common.GetCompactSummary(),
            _ => string.Empty
        };
    }
}
