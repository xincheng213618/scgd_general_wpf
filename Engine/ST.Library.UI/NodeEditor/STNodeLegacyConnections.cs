using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ST.Library.UI.NodeEditor;

// STND v1 predates saved port layouts. Preserve its global indices rather than
// guessing how many ports an unavailable type used to have and miswiring neighbours.
public sealed class STNodeLegacyConnections
{
    [JsonInclude] internal STNodeLegacySpan[] Nodes { get; init; }
    [JsonInclude] internal long[] Connections { get; init; }

    public HashSet<Guid> GetPlaceholderIds() => Nodes.Where(span => span.InputCount < 0).Select(span => span.NodeId).ToHashSet();

    internal static STNodeLegacyConnections Capture(IReadOnlyList<STNode> nodes, long[] connections) => new()
    {
        Nodes = nodes.Select(node => new STNodeLegacySpan
        {
            NodeId = node.Guid,
            InputCount = node is STMissingNode { HasSavedPortLayout: false } ? -1 : node.GetAllInputOptions().Length,
            OutputCount = node is STMissingNode { HasSavedPortLayout: false } ? -1 : node.GetAllOutputOptions().Length
        }).ToArray(),
        Connections = connections
    };

    internal byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this);

    public static STNodeLegacyConnections Deserialize(byte[] data)
    {
        try
        {
            var archive = JsonSerializer.Deserialize<STNodeLegacyConnections>(data);
            if (archive?.Nodes == null || archive.Connections == null || archive.Nodes.Length > 10_000
                || archive.Connections.Length > 100_000 || archive.Nodes.Any(node => node == null || node.NodeId == Guid.Empty
                    || node.InputCount < -1 || node.OutputCount < -1 || node.InputCount > 100_000 || node.OutputCount > 100_000)
                || archive.Nodes.Select(node => node.NodeId).Distinct().Count() != archive.Nodes.Length
                || archive.Connections.Any(packed => packed < 0 || (packed >> 32) >= 1_000_000 || unchecked((uint)packed) >= 1_000_000)
                || archive.Connections.Distinct().Count() != archive.Connections.Length)
                throw new InvalidDataException("旧流程连线记录无效。");
            return archive;
        }
        catch (JsonException ex) { throw new InvalidDataException("旧流程连线记录无效。", ex); }
    }

    // Rebuild indices in the original saved order. Once a span is unknown,
    // both endpoints must precede it to prove the mapping. Keep only the
    // unresolved wires in the archive so a user can edit the visible ones.
    public STNodeLegacyConnections Restore<TPort>(
        Func<Guid, (TPort[] Inputs, TPort[] Outputs)> getPorts,
        Func<TPort, bool> isEmpty,
        Action<TPort, TPort> connect)
    {
        var options = new List<TPort>();
        bool complete = true, hasEmpty = false;
        foreach (STNodeLegacySpan span in Nodes)
        {
            var (inputs, outputs) = getPorts(span.NodeId);
            if (inputs == null || outputs == null)
            {
                complete = false;
                break;
            }
            int inputCount = span.InputCount < 0 ? inputs.Length : span.InputCount;
            int outputCount = span.OutputCount < 0 ? outputs.Length : span.OutputCount;
            if (inputCount > inputs.Length || outputCount > outputs.Length)
                throw new InvalidDataException("原结点端口结构发生变化，无法恢复旧连线。");
            foreach (TPort option in inputs.Take(inputCount).Concat(outputs.Take(outputCount)))
            {
                if (isEmpty(option))
                {
                    if (hasEmpty) continue;
                    hasEmpty = true;
                }
                options.Add(option);
            }
            if (options.Count > 1_000_000) throw new InvalidDataException("流程端口总数量超过限制。");
        }
        List<long> unresolved = null;
        foreach (long packed in Connections)
        {
            long outputIndex = packed >> 32, inputIndex = unchecked((uint)packed);
            if (outputIndex < 0 || outputIndex >= options.Count || inputIndex >= options.Count)
            {
                if (complete) throw new InvalidDataException("旧流程连线引用了不存在的端口。");
                (unresolved ??= new()).Add(packed);
                continue;
            }
            connect(options[(int)outputIndex], options[(int)inputIndex]);
        }
        return unresolved == null ? null : new STNodeLegacyConnections { Nodes = Nodes, Connections = unresolved.ToArray() };
    }
}

internal sealed class STNodeLegacySpan
{
    public STNodeLegacySpan() { }
    public Guid NodeId { get; init; }
    public int InputCount { get; init; }
    public int OutputCount { get; init; }
}
