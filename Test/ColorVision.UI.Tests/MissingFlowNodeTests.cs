using ColorVision.Engine.FlowProcessing.Compilation;
using ColorVision.Engine.Templates.Flow;
using FlowEngineLib;
using FlowEngineLib.End;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;

namespace ColorVision.UI.Tests;

// Protects unavailable plugin/removed-node loading, opaque data preservation and
// the execution boundary. Unknown business properties must never be interpreted.
public sealed class MissingFlowNodeTests
{
    private const string MissingModel = "Absent.Plugin.dll|Absent.Plugin.InspectionNode";
    private const string MissingType = "33333333-4444-5555-6666-777777777777";
    private const string LegacyConnectionsKey = "__STNode.LegacyConnections";

    [Fact]
    public void UnknownLegacyTypeOnlyHidesUncertainWiresAndNeverReplaysAnEditedWire() => StaTest.Run(() =>
    {
        var raw = ReadCanvas(CreateGraph(true));
        var data = Canvas([raw.Payloads[0], raw.Payloads[2], raw.Payloads[1]], [Wire(2, 3), Wire(5, 6)]);
        using var container = new CVNodeContainer();
        container.LoadCanvas(data);
        Assert.Single(new FlowCanvasCatalogBuilder().Build(data).SemanticDocument.Edges);
        var saved = ReadCanvas(container.GetCanvasData());
        Assert.Equal(Wire(2, 3), Assert.Single(saved.Connections));
        // Remove the visible edge and bring back the plugin. Only the second wire should return.
        container.LoadCanvas(RestoreFixtureIdentity(Canvas(saved.Payloads, [])));
        var restored = Assert.Single(STNodeCanvasWriter.GetConnections(container.Nodes.Cast<STNode>()));
        Assert.Equal("后续", restored.Output.Owner.Title);
        Assert.Equal("原始检查", restored.Input.Owner.Title);
    });

    private static long Wire(int output, int input) => ((long)output << 32) | (uint)input;

    private static byte[] Canvas(byte[][] payloads, long[] connections)
    {
        using var data = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(data, payloads, connections, 10, 10, 1);
        return data.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingNodePreservesIdentityOpaqueDataAndConnectionsAcrossColdReload(bool legacy) => StaTest.Run(() =>
    {
        byte[] original = CreateGraph(legacy);
        using var first = new CVNodeContainer();
        first.LoadCanvas(original);
        STMissingNode missing = Assert.Single(first.Nodes.OfType<STMissingNode>());
        Assert.Equal(MissingModel, missing.OriginalModelKey);
        Assert.Equal(MissingType, missing.OriginalTypeKey);
        Assert.Equal("原始检查", missing.Title);
        Assert.Contains("原模板-Ω", missing.SavedContent);
        Assert.Contains("Base64:", missing.SavedContent);
        Assert.Equal(!legacy, missing.HasSavedPortLayout);
        Assert.Equal(legacy ? 0 : 3, STNodeCanvasWriter.GetConnections(first.Nodes.Cast<STNode>()).Length);
        Guid originalId = missing.Guid;
        missing.Left += 70;
        missing.Top += 30;

        byte[] saved = first.GetCanvasData();
        using var second = new CVNodeContainer();
        second.LoadCanvas(saved);
        STMissingNode restored = Assert.Single(second.Nodes.OfType<STMissingNode>());
        Assert.Equal(originalId, restored.Guid);
        Assert.Equal(missing.Left, restored.Left);
        Assert.Equal(missing.Top, restored.Top);
        var before = STNodeSavedState.Parse(GetPayloads(original)[1]);
        var after = STNodeSavedState.Parse(restored.GetSaveData());
        Assert.Equal(before.ModelKey, after.ModelKey);
        Assert.Equal(before.TypeKey, after.TypeKey);
        foreach (var property in before.Properties.Where(property => property.Key is not "Left" and not "Top"))
            Assert.Equal(property.Value, after.Properties[property.Key]);
        Assert.Equal(legacy ? 0 : 3, STNodeCanvasWriter.GetConnections(second.Nodes.Cast<STNode>()).Length);
        if (legacy)
            Assert.Contains(GetPayloads(second.GetCanvasData()), payload => STNodeSavedState.Parse(payload).Properties.ContainsKey(LegacyConnectionsKey));

        // Simulate availability of the original plugin by restoring its registered identity.
        byte[] recovered = RestoreFixtureIdentity(second.GetCanvasData());
        using var recoveredContainer = new CVNodeContainer();
        recoveredContainer.LoadCanvas(recovered);
        MissingNodeFixtureNode fixture = Assert.Single(recoveredContainer.Nodes.OfType<MissingNodeFixtureNode>(), node => node.Guid == originalId);
        Assert.Equal("原模板-Ω", fixture.TemplateName);
        Assert.Equal(3, STNodeCanvasWriter.GetConnections(recoveredContainer.Nodes.Cast<STNode>()).Length);
    });

    [Fact]
    public void MissingNodeBlocksBothEngineAndDirectStartUntilRemoved() => StaTest.Run(() =>
    {
        var start = new FlowGraphTestStartNode();
        var end = new CVEndNode();
        var fixture = new MissingNodeFixtureNode();
        fixture.Create();
        var missingPayload = STNodeSavedState.Parse(fixture.GetSaveData());
        using var container = new CVNodeContainer();
        start.Create(); end.Create();
        container.Nodes.Add(start); container.Nodes.Add(end);
        start.m_op_start.ConnectOption(end.m_in_start, isOwnerOfOwner: false);
        var payloads = GetPayloads(container.GetCanvasData()).Append(STNodeSavedState.Write(MissingModel, MissingType, missingPayload.Properties)).ToArray();
        using var data = new MemoryStream();
        // The known start/end ports keep their original packed connection.
        var raw = ReadCanvas(container.GetCanvasData());
        STNodeCanvasWriter.WriteRaw(data, payloads, raw.Connections, 10, 10, 1);
        container.LoadCanvas(data.ToArray());
        using var control = new FlowEngineControl(container, false, new FlowNodeManager());
        Assert.Contains(MissingModel, control.ExecutionBlockReason);
        Assert.False(control.CanStartNode("FixtureStart"));
        var failure = control.AssertStartRejected("FixtureStart", "SYNTHETIC-MISSING");
        Assert.Contains(MissingModel, failure.Message);
        var loadedStart = Assert.Single(container.Nodes.OfType<FlowGraphTestStartNode>());
        Assert.Null(loadedStart.GetCFC("SYNTHETIC-MISSING"));
        Assert.Null(loadedStart.TryStartRun("SYNTHETIC-DIRECT"));
        Assert.False(control.IsRunning);
        container.Nodes.Remove(Assert.Single(container.Nodes.OfType<STMissingNode>()));
        Assert.Null(control.ExecutionBlockReason);
        var run = control.StartReadyRun("FixtureStart", "SYNTHETIC-REPAIRED");
        var completed = run.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.Equal(("SYNTHETIC-REPAIRED", FlowStatus.Completed), (completed.SerialNumber, completed.Status));
    });

    private static byte[] CreateGraph(bool legacy)
    {
        using var container = new CVNodeContainer();
        var source = new MissingNodeFixtureNode { Title = "来源", Left = 20, Top = 70 };
        var missing = new MissingNodeFixtureNode { Title = "原始检查", TemplateName = "原模板-Ω", Left = 300, Top = 70 };
        var sink = new MissingNodeFixtureNode { Title = "后续", Left = 580, Top = 70 };
        foreach (var node in new[] { source, missing, sink }) { node.Create(); container.Nodes.Add(node); }
        Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[0].ConnectOption(missing.GetAllInputOptions()[0], false));
        Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[0].ConnectOption(missing.GetAllInputOptions()[1], false));
        Assert.Equal(ConnectionStatus.Connected, missing.GetAllOutputOptions()[0].ConnectOption(sink.GetAllInputOptions()[0], false));
        var raw = ReadCanvas(container.GetCanvasData());
        var state = STNodeSavedState.Parse(raw.Payloads[1]);
        if (legacy) state.Properties.Remove(STNodeSavedState.PortLayoutKey);
        raw.Payloads[1] = STNodeSavedState.Write(MissingModel, MissingType, state.Properties);
        using var result = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(result, raw.Payloads, raw.Connections, 10, 10, 1);
        return result.ToArray();
    }

    private static byte[] RestoreFixtureIdentity(byte[] data, Type? type = null)
    {
        type ??= typeof(MissingNodeFixtureNode);
        var raw = ReadCanvas(data);
        for (int i = 0; i < raw.Payloads.Length; i++)
        {
            var state = STNodeSavedState.Parse(raw.Payloads[i]);
            if (state.ModelKey == MissingModel)
                raw.Payloads[i] = STNodeSavedState.Write(STNodeTypeRegistry.GetModelByType(type), type.GUID.ToString(), state.Properties);
        }
        using var result = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(result, raw.Payloads, raw.Connections, 10, 10, 1);
        return result.ToArray();
    }

    private static byte[][] GetPayloads(byte[] data) => ReadCanvas(data).Payloads;

    private static (byte[][] Payloads, long[] Connections) ReadCanvas(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(FlowPackageStnValidator.ValidateAndDecompress(data)));
        reader.ReadSingle(); reader.ReadSingle(); reader.ReadSingle();
        byte[][] payloads = Enumerable.Range(0, reader.ReadInt32()).Select(_ => reader.ReadBytes(reader.ReadInt32())).ToArray();
        long[] connections = Enumerable.Range(0, reader.ReadInt32()).Select(_ => reader.ReadInt64()).ToArray();
        return (payloads, connections);
    }
}

public sealed class MissingNodeFixtureNode : STNode
{
    [STNodeProperty("模板", "模板", true)]
    public string TemplateName { get; set; } = string.Empty;

    protected override void OnCreate()
    {
        InputOptions.Add("IN_IMG", typeof(string), true);
        InputOptions.Add("IN_CAD", typeof(string), true);
        OutputOptions.Add("OUT", typeof(string), false);
    }

    protected override void OnSaveNode(Dictionary<string, byte[]> data) => data["Vendor.Binary"] = [0xff, 0, 1, 0xfe];
}
