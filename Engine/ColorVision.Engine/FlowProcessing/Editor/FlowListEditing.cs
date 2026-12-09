using ColorVision.Engine.FlowProcessing.Nodes;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.Editor;

internal static class FlowListEditing
{
    internal static bool IsStepType(Type type)
    {
        if (type.IsAbstract || !typeof(CVCommonNode).IsAssignableFrom(type)
            || typeof(BaseStartNode).IsAssignableFrom(type) || typeof(CVEndNode).IsAssignableFrom(type)
            || typeof(CVBaseServerNodeHub).IsAssignableFrom(type) || typeof(ICVLoopNextNode).IsAssignableFrom(type)
            || type == typeof(ConditionBranchNode) || type == typeof(ManualBranchNode) || type == typeof(AnyPathMergeNode)
            || type == typeof(FlowTerminationNode) || type == typeof(LoopNode) || type == typeof(LoopNextNode)
            || type == typeof(LocalMtfNode) || type == typeof(LocalCalibrationRealPoiNode)
            || type == typeof(LocalRealPoiNode) || type == typeof(LocalSpectrumCalibrationNode))
            return false;

        for (Type? current = type; current != null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(CVBaseLoopServerNode<>))
                return false;
        }
        return true;
    }

    internal static bool CanInsertAfter(STNodeEditor editor, STNode predecessor)
        => TryGetBridge(editor, predecessor, out _, out _);

    internal static bool CanInsertFirstBetweenExistingBoundaries(STNodeEditor editor, BaseStartNode start, CVEndNode end)
        => editor.Nodes.Count == 2 && TryGetVacantBoundaryPorts(editor, start, end, out _, out _);

    internal static bool TryInsertFirst(STNodeEditor editor, STNode start, STNode newNode, STNode end)
    {
        bool addBoundaries = editor.Nodes.Count == 0;
        if (start is not BaseStartNode startNode || end is not CVEndNode endNode
            || !TryGetVacantBoundaryPorts(editor, startNode, endNode, out STNodeOption startOutput, out STNodeOption endInput)
            || !TryGetStepPorts(newNode, out STNodeOption input, out STNodeOption output)
            || !CanConnect(startOutput, input) || (output.DataType != typeof(object) && !CanConnect(output, endInput)))
            return false;

        return ApplyEdit(editor, Properties.Resources.Add, () =>
        {
            if (addBoundaries)
                editor.Nodes.Add(start);
            editor.Nodes.Add(newNode);
            if (addBoundaries)
                editor.Nodes.Add(end);
            return SetConnection(startOutput, input, connected: true)
                && SetConnection(output, endInput, connected: true);
        });
    }

    internal static bool TryInsertAfter(STNodeEditor editor, STNode predecessor, STNode newNode)
    {
        if (!TryGetBridge(editor, predecessor, out STNodeOption source, out STNodeOption target)
            || !TryGetStepPorts(newNode, out STNodeOption input, out STNodeOption output))
            return false;

        return ApplyEdit(editor, Properties.Resources.Add, () =>
        {
            editor.Nodes.Add(newNode);
            return SetConnection(source, target, connected: false)
                && SetConnection(source, input, connected: true)
                && SetConnection(output, target, connected: true);
        });
    }

    internal static bool CanDeleteStep(STNodeEditor editor, STNode node)
        => CanEdit(editor) && ReferenceEquals(node.Owner, editor) && editor.Nodes.Contains(node)
            && node is not (BaseStartNode or CVEndNode)
            && node is (CVCommonNode { RepeatRegionId.Length: 0 } or LogicalANDNode);

    internal static bool TryDeleteStep(STNodeEditor editor, STNode node)
    {
        if (!CanDeleteStep(editor, node))
            return false;

        var bridge = GetDeletionBridge(editor, node);
        return ApplyEdit(editor, Properties.Resources.Delete, () =>
        {
            editor.Nodes.Remove(node);
            return bridge is not { } link || CanConnect(link.Output, link.Input)
                && SetConnection(link.Output, link.Input, connected: true);
        });
    }

    internal static bool IsEditableInput(STNodeEditor editor, STNodeOption input)
    {
        if (!CanEdit(editor) || !IsEditableFlowOption(input) || !input.IsInput || !input.IsSingle
            || input.Owner is not { } target || !IsEditableOwner(editor, target)
            || !target.GetAllInputOptions().Contains(input) || input.ConnectionCount > 1)
            return false;

        STNodeOption? source = input.ConnectedOption.SingleOrDefault();
        return source == null || IsEditableOutput(editor, source) && source.ConnectedOption.Contains(input);
    }

    internal static IReadOnlyList<STNodeOption> GetAvailableSources(STNodeEditor editor, STNodeOption input)
    {
        if (!IsEditableInput(editor, input))
            return [];

        STNode? previousSource = input.ConnectedOption.SingleOrDefault()?.Owner;
        var outgoing = editor.GetConnections().ToLookup(link => link.Output.Owner);
        return editor.Nodes.Cast<STNode>()
            .Where(node => IsEditableOwner(editor, node))
            .SelectMany(node => node.GetAllOutputOptions())
            .Where(output => IsFlowOption(output) && CanUseSource(output, input)
                && FlowListProjection.HasSupportedFanOut(outgoing, previousSource, output.Owner))
            .ToArray();
    }

    internal static bool TrySetInputSource(STNodeEditor editor, STNodeOption input, STNodeOption output)
    {
        if (!IsEditableInput(editor, input) || !IsEditableOutput(editor, output) || !CanUseSource(output, input))
            return false;

        STNodeOption? previous = input.ConnectedOption.SingleOrDefault();
        if (ReferenceEquals(previous, output))
            return true;
        var outgoing = editor.GetConnections().ToLookup(link => link.Output.Owner);
        if (!FlowListProjection.HasSupportedFanOut(outgoing, previous?.Owner, output.Owner))
            return false;

        return ApplyEdit(editor, Properties.Resources.Flow_NodeInspector_Input, () =>
            (previous == null || SetConnection(previous, input, connected: false))
            && SetConnection(output, input, connected: true));
    }

    private static bool CanEdit(STNodeEditor editor) => editor.EnableEdit && editor.EnableHistory && !editor.IsReplayingHistory;

    private static bool TryGetVacantBoundaryPorts(STNodeEditor editor, BaseStartNode start, CVEndNode end,
        out STNodeOption startOutput, out STNodeOption endInput)
    {
        startOutput = STNodeOption.Empty;
        endInput = STNodeOption.Empty;
        if (!CanEdit(editor))
            return false;

        bool hasVacantBoundaries = editor.Nodes.Count switch
        {
            0 => IsDetached(start) && IsDetached(end),
            2 => editor.Nodes.Contains(start) && editor.Nodes.Contains(end)
                && IsEditableOwner(editor, start) && IsEditableOwner(editor, end)
                && Ports(start).Concat(Ports(end)).All(port => port.ConnectionCount == 0),
            _ => false
        };
        if (!hasVacantBoundaries
            || SingleFlowOption(start.GetAllOutputOptions()) is not { } output
            || SingleFlowOption(end.GetAllInputOptions()) is not { IsSingle: true } input)
            return false;

        startOutput = output;
        endInput = input;
        return true;
    }

    private static bool TryGetStepPorts(STNode node, out STNodeOption input, out STNodeOption output)
    {
        input = STNodeOption.Empty;
        output = STNodeOption.Empty;
        if (!IsStepType(node.GetType()) || !IsDetached(node))
            return false;
        if (FlowListProjection.TryGetPairedHubPorts(node, out input, out output))
            return true;
        if (SingleFlowOption(node.GetAllInputOptions()) is not { IsSingle: true } stepInput
            || SingleFlowOption(node.GetAllOutputOptions()) is not { } stepOutput)
            return false;

        input = stepInput;
        output = stepOutput;
        return true;
    }

    private static bool TryGetBridge(STNodeEditor editor, STNode predecessor, out STNodeOption source, out STNodeOption target)
    {
        source = STNodeOption.Empty;
        target = STNodeOption.Empty;
        if (!CanEdit(editor) || !IsEditableOwner(editor, predecessor)
            || SingleEditableFlowOption(predecessor, isInput: false) is not { ConnectionCount: 1 } predecessorOutput
            || predecessorOutput.ConnectedOption.Single() is not { IsInput: true, IsSingle: true, ConnectionCount: 1 } successorInput
            || !IsEditableInput(editor, successorInput)
            || !ReferenceEquals(SingleEditableFlowOption(successorInput.Owner, isInput: true), successorInput))
            return false;

        source = predecessorOutput;
        target = successorInput;
        return true;
    }

    private static ConnectionInfo? GetDeletionBridge(STNodeEditor editor, STNode node)
    {
        STNodeOption[] inputs = node.GetAllInputOptions();
        STNodeOption[] outputs = node.GetAllOutputOptions();
        if (node is not LogicalANDNode && (SingleEditableFlowOption(node, isInput: true) == null
            || SingleEditableFlowOption(node, isInput: false) == null))
            return null;

        STNodeOption[] sources = inputs.SelectMany(port => port.ConnectedOption).Take(2).ToArray();
        STNodeOption[] targets = outputs.SelectMany(port => port.ConnectedOption).Take(2).ToArray();
        if (sources.Length != 1 || targets.Length != 1)
            return null;

        STNodeOption source = sources[0];
        STNodeOption target = targets[0];
        if (source.IsInput || source.ConnectionCount != 1 || !target.IsInput || !target.IsSingle || target.ConnectionCount != 1
            || source.Owner is not { LockOption: false } sourceNode || target.Owner is not { LockOption: false } targetNode
            || !ReferenceEquals(sourceNode.Owner, editor) || !ReferenceEquals(targetNode.Owner, editor)
            || !ReferenceEquals(SingleEditableFlowOption(sourceNode, isInput: false), source)
            || !ReferenceEquals(SingleEditableFlowOption(targetNode, isInput: true), target))
            return null;

        return new ConnectionInfo { Output = source, Input = target };
    }

    private static bool CanUseSource(STNodeOption output, STNodeOption input)
        => input.ConnectedOption.Contains(output)
            || output.CanConnect(input) == ConnectionStatus.Connected
            && input.CanConnect(output) is ConnectionStatus.Connected or ConnectionStatus.SingleOption;

    private static bool CanConnect(STNodeOption output, STNodeOption input)
        => output.CanConnect(input) == ConnectionStatus.Connected && input.CanConnect(output) == ConnectionStatus.Connected;

    private static bool IsEditableOutput(STNodeEditor editor, STNodeOption output)
        => !output.IsInput && IsEditableFlowOption(output) && output.Owner is { } node
            && IsEditableOwner(editor, node) && node.GetAllOutputOptions().Contains(output);

    private static bool IsEditableOwner(STNodeEditor editor, STNode node)
        => ReferenceEquals(node.Owner, editor) && CanEditNodeConnections(node);

    private static bool CanEditNodeConnections(STNode node)
        => !node.LockOption && node is (CVCommonNode { RepeatRegionId.Length: 0 } or LogicalANDNode)
            && !Ports(node).Any(option => option.DataType == typeof(CVLoopCFC) && option.ConnectionCount != 0);

    private static bool IsDetached(STNode node)
        => node.Owner == null && CanEditNodeConnections(node) && Ports(node).All(option => option.ConnectionCount == 0);

    private static IEnumerable<STNodeOption> Ports(STNode node)
        => node.GetAllInputOptions().Concat(node.GetAllOutputOptions());

    private static STNodeOption? SingleFlowOption(STNodeOption[] options)
    {
        STNodeOption[] flowOptions = options.Where(option => option.DataType == typeof(CVStartCFC)).Take(2).ToArray();
        return flowOptions.Length == 1 && IsFlowOption(flowOptions[0]) ? flowOptions[0] : null;
    }

    private static bool IsFlowOption(STNodeOption option)
        => option.GetType() == typeof(STNodeOption) && option.DataType == typeof(CVStartCFC);

    private static STNodeOption? SingleEditableFlowOption(STNode node, bool isInput)
    {
        if (FlowListProjection.TryGetPairedHubPorts(node, out var input, out var output))
            return isInput ? input : output;
        return SingleFlowOption(isInput ? node.GetAllInputOptions() : node.GetAllOutputOptions());
    }

    private static bool IsEditableFlowOption(STNodeOption option)
        => IsFlowOption(option) || (option.DataType == typeof(CVStartCFC) && option.Owner is { } node
            && FlowListProjection.TryGetPairedHubPorts(node, out var input, out var output)
            && ReferenceEquals(option, option.IsInput ? input : output));

    private static bool ApplyEdit(STNodeEditor editor, string description, Func<bool> edit)
    {
        using STNodeEditTransaction transaction = editor.BeginEditTransaction(description);
        bool succeeded = false;
        try
        {
            succeeded = edit();
            return succeeded;
        }
        finally
        {
            if (!succeeded)
                transaction.Cancel();
        }
    }

    private static bool SetConnection(STNodeOption output, STNodeOption input, bool connected)
    {
        bool wasConnected = output.ConnectedOption.Contains(input);
        if (wasConnected == connected || input.ConnectedOption.Contains(output) != wasConnected)
            return false;

        bool succeeded = false;
        try
        {
            ConnectionStatus expected = connected ? ConnectionStatus.Connected : ConnectionStatus.DisConnected;
            ConnectionStatus result = connected ? output.ConnectOption(input) : output.DisConnectOption(input);
            succeeded = result == expected
                && output.ConnectedOption.Contains(input) == connected && input.ConnectedOption.Contains(output) == connected;
            return succeeded;
        }
        finally
        {
            // A port callback can interrupt the native edit before it records a history operation.
            // Restore the pair before the enclosing transaction rolls back its other changes.
            if (!succeeded)
            {
                if (wasConnected)
                {
                    output.ConnectedOption.Add(input);
                    input.ConnectedOption.Add(output);
                }
                else
                {
                    output.ConnectedOption.Remove(input);
                    input.ConnectedOption.Remove(output);
                }
            }
        }
    }
}
