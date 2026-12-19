using ColorVision.Engine.FlowProcessing.Compilation;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates.Flow;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Text;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

// Protects unavailable plugin/removed-node loading, opaque data preservation and
// the execution boundary. Unknown business properties must never be interpreted.
public sealed class MissingFlowNodeTests
{
    private const string MissingModel = "Absent.Plugin.dll|Absent.Plugin.InspectionNode";
    private const string MissingType = "33333333-4444-5555-6666-777777777777";
    private const string LegacyConnectionsKey = "__STNode.LegacyConnections";
    private const string ComplianceModel = "FlowEngineLib.dll|FlowEngineLib.Node.Algorithm.AlgComplianceMathNode";

    [Fact]
    public void LegacyCopiesGetStableDistinctIdsWithoutMovingWiresOrChangingOriginalBytes() => StaTest.Run(() =>
    {
        var raw = ReadCanvas(RestoreFixtureIdentity(CreateGraph(false)));
        var hub = new CVCommonNodeHub();
        hub.Create();
        var nodes = raw.Payloads.Append(hub.GetSaveData()).Select(STNodeSavedState.Parse).ToArray();
        Guid repeated = hub.Guid;
        byte[][] Payloads(bool legacy) => nodes.Select(state =>
        {
            state.Properties["Guid"] = repeated.ToByteArray();
            if (legacy) state.Properties.Remove(STNodeSavedState.PortLayoutKey);
            return STNodeSavedState.Write(state.ModelKey, state.TypeKey, state.Properties);
        }).ToArray();

        byte[] invalidModern = Canvas(Payloads(false), raw.Connections);
        byte[] original = Canvas(Payloads(true), raw.Connections);
        byte[] copy = original.ToArray();
        using var editor = new STNodeEditor();
        editor.LoadCanvas(original);
        var ids = editor.Nodes.Cast<STNode>().Select(node => node.Guid).ToArray();
        Assert.Equal(repeated, ids[0]);
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(ids[^1].ToString(), Assert.Single(editor.Nodes.OfType<CVCommonNodeHub>()).NodeID);
        var decoded = StnV1NeutralCodec.Decode(original, new());
        Assert.Equal(ids, decoded.Nodes.Select(node => node.NodeId));
        Assert.Equal(ids[^1].ToString(), Encoding.UTF8.GetString(STNodeSavedState.Parse(decoded.Nodes[^1].Payload).Properties["NodeID"]));
        Assert.Equal(raw.Connections, ReadCanvas(editor.GetCanvasData()).Connections);
        using var container = new CVNodeContainer();
        foreach (byte[] data in new[] { original, editor.GetCanvasData() })
        {
            container.LoadCanvas(data);
            Assert.Equal(ids, container.Nodes.Cast<STNode>().Select(node => node.Guid));
        }
        Assert.Equal(copy, original);
        Assert.Throws<InvalidDataException>(() => editor.LoadCanvas(invalidModern));
        Assert.Equal(ids, editor.Nodes.Cast<STNode>().Select(node => node.Guid));
        Assert.Throws<FlowCompilationException>(() => StnV1NeutralCodec.Decode(invalidModern, new()));
    });

    [Fact]
    public void RetiredComplianceNodeKeepsItsWireToAnAndHubWithoutBecomingExecutable() => StaTest.Run(() =>
    {
        var source = new MissingNodeFixtureNode();
        var and = new LogicalANDNode();
        source.Create();
        and.Create();
        var missing = STNodeSavedState.Parse(ReadCanvas(CreateGraph(true)).Payloads[1]);
        var payload = STNodeSavedState.Write(ComplianceModel, MissingType, missing.Properties);
        byte[] data = Canvas([source.GetSaveData(), payload, and.GetSaveData()], [Wire(2, 3), Wire(4, 5)]);
        using var container = new CVNodeContainer();
        for (int read = 0; read < 2; read++)
        {
            container.LoadCanvas(data);
            STMissingNode placeholder = Assert.Single(container.Nodes.OfType<STMissingNode>());
            Assert.Equal(ComplianceModel, placeholder.OriginalModelKey);
            Assert.Equal("IN", Assert.Single(placeholder.GetAllInputOptions()).Text);
            STNodeOption output = Assert.Single(placeholder.GetAllOutputOptions());
            Assert.IsType<LogicalANDNode>(Assert.Single(output.ConnectedOption).Owner);
            Assert.NotNull(STMissingNode.GetExecutionBlockReason(container.Nodes.Cast<STNode>()));
            Assert.Equal(2, new FlowCanvasCatalogBuilder().Build(data).SemanticDocument.Edges.Count);
            Assert.Equal(FlowCompilationError.UnknownNodeType,
                Assert.Throws<FlowCompilationException>(() => StnV1NeutralCodec.Decode(data, new())).Error);
            data = container.GetCanvasData();
        }
    });

    [Fact]
    public void PreviouslyArchivedPortsUseOriginalOrderAndDoNotShiftNewConnections() => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        container.LoadCanvas(CreateGraph(true));
        var raw = ReadCanvas(container.GetCanvasData());
        var saved = STNodeSavedState.Parse(raw.Payloads[1]);
        Assert.True(saved.Properties.ContainsKey(LegacyConnectionsKey));
        raw.Payloads[1] = STNodeSavedState.Write("FlowEngineLib.dll|FlowEngineLib.Node.POI.BuildPOI2Node", MissingType, saved.Properties);
        // The saved placeholder occupied no indices. Port 4 was the sink's second input.
        byte[] data = Canvas(raw.Payloads, [Wire(2, 4)]);
        for (int read = 0; read < 2; read++)
        {
            container.LoadCanvas(data);
            var missing = Assert.Single(container.Nodes.OfType<STMissingNode>());
            Assert.Equal(new[] { "IN_IMG", "IN_CAD" }, missing.GetAllInputOptions().Select(port => port.Text));
            Assert.All(missing.GetAllInputOptions(), port => Assert.Single(port.ConnectedOption));
            var sink = container.Nodes.Cast<STNode>().Single(node => node.Title == "后续");
            Assert.Equal("来源", Assert.Single(sink.GetAllInputOptions()[1].ConnectedOption).Owner.Title);
            Assert.Equal(4, new FlowCanvasCatalogBuilder().Build(data).SemanticDocument.Edges.Count);
            data = container.GetCanvasData();
            var properties = STNodeSavedState.Parse(ReadCanvas(data).Payloads[1]).Properties;
            Assert.True(properties.ContainsKey(STNodeSavedState.PortLayoutKey));
            Assert.False(properties.ContainsKey(STNodeSavedState.LegacyPlaceholderKey));
            Assert.False(properties.ContainsKey(LegacyConnectionsKey));
        }
    });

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

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void MissingSourceKeepsTimerChannelsAndTheWireToAndUntilItReturns(bool legacy, bool connectAnd) => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        var timer = new FlowEngineLib.simulator.Timer();
        var and = new LogicalANDNode();
        var source = new FlowGraphTestStartNode();
        foreach (var node in new STNode[] { timer, and, source }) { node.Create(); container.Nodes.Add(node); }
        int channels = connectAnd ? 1 : 2;
        timer.OnLoadNode(new() { ["count"] = BitConverter.GetBytes(channels) });
        Assert.Equal(ConnectionStatus.Connected, source.m_op_start.ConnectOption(timer.GetAllInputOptions()[^1], false));
        if (connectAnd)
            Assert.Equal(ConnectionStatus.Connected, timer.GetAllOutputOptions()[0].ConnectOption(and.GetAllInputOptions()[0], false));

        var data = HideLastSource(container.GetCanvasData(), legacy);
        for (int read = 0; read < 2; read++)
        {
            container.LoadCanvas(data);
            var loaded = Assert.Single(container.Nodes.OfType<FlowEngineLib.simulator.Timer>());
            Assert.Equal(channels, loaded.InputOptionsCount);
            if (connectAnd) Assert.IsType<LogicalANDNode>(Assert.Single(loaded.GetAllOutputOptions()[0].ConnectedOption).Owner);
            if (!legacy) Assert.Equal(typeof(CVStartCFC), loaded.GetAllInputOptions()[0].DataType);
            Assert.Equal((legacy ? 0 : 1) + (connectAnd ? 1 : 0), new FlowCanvasCatalogBuilder().Build(data).SemanticDocument.Edges.Count);
            data = container.GetCanvasData();
        }
        container.LoadCanvas(RestoreFixtureIdentity(data, typeof(FlowGraphTestStartNode)));
        var restored = Assert.Single(container.Nodes.OfType<FlowEngineLib.simulator.Timer>());
        Assert.Equal(channels, restored.InputOptionsCount);
        Assert.IsType<FlowGraphTestStartNode>(Assert.Single(restored.GetAllInputOptions()[^1].ConnectedOption).Owner);
        Assert.Equal(connectAnd ? 2 : 1, STNodeCanvasWriter.GetConnections(container.Nodes.Cast<STNode>()).Length);
    });

    [Fact]
    public void MissingCustomWireTypeKeepsHubChainVisibleOnlyWhileTheSourceIsMissing() => StaTest.Run(() =>
    {
        var first = new CVCommonNodeHub();
        var second = new CVCommonNodeHub();
        var source = new MissingNodeFixtureNode();
        using var editor = new STNodeEditor();
        foreach (STNode node in new STNode[] { first, second, source }) { node.Create(); editor.Nodes.Add(node); }
        Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[0].ConnectOption(first.GetAllInputOptions()[0]));
        Assert.Equal(ConnectionStatus.Connected, first.GetAllOutputOptions()[0].ConnectOption(second.GetAllInputOptions()[0]));

        byte[] data = HideLastSource(editor.GetCanvasData(), false);
        editor.LoadCanvas(data);
        Assert.Equal(2, editor.GetConnections().Length);
        Assert.IsType<STMissingNode>(editor.Nodes[2]);
        editor.LoadCanvas(RestoreFixtureIdentity(editor.GetCanvasData()));
        Assert.Equal(2, editor.GetConnections().Length);
        Assert.Equal(typeof(string), editor.Nodes[1].GetAllInputOptions()[0].DataType);

        // Removing the only type anchor from a complete graph must still fail.
        var raw = ReadCanvas(editor.GetCanvasData());
        var error = Assert.Throws<InvalidDataException>(() => editor.LoadCanvas(Canvas(raw.Payloads[..2], [raw.Connections[0]])));
        Assert.Contains(nameof(ConnectionStatus.ErrorType), error.Message);
        Assert.Equal(2, editor.GetConnections().Length);
    });

    [Fact]
    public void DisconnectingVisibleHubWireDoesNotShiftArchivedInputs() => StaTest.Run(() =>
    {
        using var editor = new STNodeEditor();
        var first = new FlowGraphTestStartNode();
        var and = new LogicalANDNode();
        var second = new FlowGraphTestStartNode();
        foreach (var node in new STNode[] { first, and, second }) { node.Create(); editor.Nodes.Add(node); }
        Assert.Equal(ConnectionStatus.Connected, first.m_op_start.ConnectOption(and.GetAllInputOptions()[0]));
        Assert.Equal(ConnectionStatus.Connected, second.m_op_start.ConnectOption(and.GetAllInputOptions()[1]));
        editor.LoadCanvas(HideLastSource(editor.GetCanvasData(), true));
        var visible = Assert.Single(STNodeCanvasWriter.GetConnections(editor.Nodes.Cast<STNode>()));
        Assert.Equal(ConnectionStatus.DisConnected, visible.Output.DisConnectOption(visible.Input));
        editor.LoadCanvas(editor.GetCanvasData());
        editor.LoadCanvas(RestoreFixtureIdentity(editor.GetCanvasData(), typeof(FlowGraphTestStartNode)));
        var restored = Assert.Single(STNodeCanvasWriter.GetConnections(editor.Nodes.Cast<STNode>()));
        Assert.Equal(second.Guid, restored.Output.Owner.Guid);
        Assert.Same(restored.Input.Owner.GetAllInputOptions()[1], restored.Input);
    });

    private static byte[] HideLastSource(byte[] data, bool legacy)
    {
        var raw = ReadCanvas(data);
        for (int i = 0; i < raw.Payloads.Length; i++)
        {
            var state = STNodeSavedState.Parse(raw.Payloads[i]);
            if (legacy) state.Properties.Remove(STNodeSavedState.PortLayoutKey);
            raw.Payloads[i] = i == raw.Payloads.Length - 1
                ? STNodeSavedState.Write(MissingModel, MissingType, state.Properties)
                : STNodeSavedState.Write(state.ModelKey, state.TypeKey, state.Properties);
        }
        return Canvas(raw.Payloads, raw.Connections);
    }

    private static long Wire(int output, int input) => ((long)output << 32) | (uint)input;

    private static byte[] Canvas(byte[][] payloads, long[] connections)
    {
        using var data = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(data, payloads, connections, 10, 10, 1);
        return data.ToArray();
    }

    [Fact]
    public void SavedNodeStateOwnsOpaquePropertyBytes()
    {
        const string key = "Vendor.原始字节";
        byte[] original = [0x00, 0xff, 0x1f, 0x80];
        byte[] saved = STNodeSavedState.Write(MissingModel, MissingType,
            new Dictionary<string, byte[]> { [key] = original });
        STNodeSavedState first = STNodeSavedState.Parse(saved);
        STNodeSavedState second = STNodeSavedState.Parse(saved);

        Array.Clear(saved);
        first.Properties[key][1] = 0;

        Assert.Equal(original, second.Properties[key]);
    }

    [Fact]
    public void MissingNodeUsesCompactWidthWithoutChangingOriginalSizeOrTitle() => StaTest.Run(() =>
    {
        var raw = ReadCanvas(CreateGraph(false));
        var state = STNodeSavedState.Parse(raw.Payloads[1]);
        state.Properties["Title"] = Encoding.UTF8.GetBytes("缺失的旧插件 · VeryLongOriginalNodeTitle");
        state.Properties["AutoSize"] = [0];
        state.Properties["Width"] = BitConverter.GetBytes(420);
        raw.Payloads[1] = STNodeSavedState.Write(state.ModelKey, state.TypeKey, state.Properties);
        using var editor = new STNodeEditor();
        editor.LoadCanvas(Canvas(raw.Payloads, raw.Connections));
        var missing = Assert.Single(editor.Nodes.OfType<STMissingNode>());
        Assert.Equal(CVCommonNode.StandardNodeWidth, missing.Width);
        Assert.Equal(3, editor.GetConnections().Length);
        var saved = STNodeSavedState.Parse(missing.GetSaveData()).Properties;
        foreach (string key in new[] { "Width", "AutoSize", "Title" })
            Assert.Equal(state.Properties[key], saved[key]);
    });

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditorClipboardAndCatalogKeepMissingNodesButExecutionCodecRejectsThem(bool legacy) => WpfTestHost.Invoke(() =>
    {
        using var editor = new STNodeEditor();
        editor.LoadCanvas(CreateGraph(legacy));
        STMissingNode missing = Assert.Single(editor.Nodes.OfType<STMissingNode>());
        byte[] selection = editor.GetNodesData(new[] { missing });
        STMissingNode copy = Assert.IsType<STMissingNode>(Assert.Single(editor.ImportSelectionData(selection)));
        Assert.NotEqual(missing.Guid, copy.Guid);
        Assert.Equal(missing.OriginalModelKey, copy.OriginalModelKey);
        Assert.Equal(STNodeSavedState.Parse(missing.GetSaveData()).Properties["Vendor.Binary"],
            STNodeSavedState.Parse(copy.GetSaveData()).Properties["Vendor.Binary"]);
        if (!legacy)
        {
            int received = 0;
            copy.GetAllInputOptions()[0].DataTransfer += (_, _) => received++;
            copy.GetAllInputOptions()[0].ReceiveData("ignored");
            Assert.Equal(0, received);
        }

        var catalog = new FlowCanvasCatalogBuilder().Build(editor.GetCanvasData());
        Assert.Equal(editor.Nodes.Count, catalog.SemanticDocument.Nodes.Count);
        Assert.Contains(catalog.SearchDocuments, node => node.NodeTypeKey.Contains("InspectionNode", StringComparison.Ordinal));
        FlowCompilationException rejected = Assert.Throws<FlowCompilationException>(() => StnV1NeutralCodec.Decode(editor.GetCanvasData(), new()));
        Assert.Equal(FlowCompilationError.UnknownNodeType, rejected.Error);

        if (legacy)
        {
            editor.Nodes.Remove(missing);
            STNode source = Assert.Single(editor.Nodes.Cast<STNode>(), node => node.Title == "来源");
            STNode sink = Assert.Single(editor.Nodes.Cast<STNode>(), node => node.Title == "后续");
            Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[0].ConnectOption(sink.GetAllInputOptions()[0]));
            editor.SetActiveNode(source); // Move it after the legacy copy in saved drawing order.
            using var recovered = new CVNodeContainer();
            byte[] recoveredData = RestoreFixtureIdentity(editor.GetCanvasData());
            recovered.LoadCanvas(recoveredData);
            Assert.Single(new FlowCanvasCatalogBuilder().Build(recoveredData).SemanticDocument.Edges);
            var connection = Assert.Single(STNodeCanvasWriter.GetConnections(recovered.Nodes.Cast<STNode>()));
            Assert.Equal("来源", connection.Output.Owner.Title);
            Assert.Equal("后续", connection.Input.Owner.Title);
        }

        using var inspector = new FlowEditorCanvas(new FlowEditorSettings());
        inspector.NodeEditor.LoadCanvas(CreateGraph(false));
        STMissingNode inspected = Assert.Single(inspector.NodeEditor.Nodes.OfType<STMissingNode>());
        inspected.SetSelected(true, false);
        inspector.NodeEditor.SetActiveNode(inspected);
        inspector.RefreshNodePropertyPanel();
        StackPanel panel = inspector.NodePropertyPanel;
        TextBox content = Assert.Single(panel.Children.OfType<TextBox>());
        Assert.True(content.IsReadOnly);
        Assert.Contains("原模板-Ω", content.Text);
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

    [Fact]
    public void InvalidKnownNodeAndCorruptMissingPayloadStillRejectWithoutReplacingCanvas() => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        container.LoadCanvas(CreateGraph(false));
        STNode[] original = container.Nodes.Cast<STNode>().ToArray();
        byte[] corrupted = CreateGraph(false);
        corrupted[^1] ^= 0x5a;
        Assert.ThrowsAny<InvalidDataException>(() => container.LoadCanvas(corrupted));
        Assert.Equal(original, container.Nodes.Cast<STNode>());
        var invalidState = STNodeSavedState.Parse(GetPayloads(CreateGraph(false))[1]);
        invalidState.Properties[STNodeSavedState.PortLayoutKey] = Encoding.UTF8.GetBytes("{broken");
        byte[][] payloads = GetPayloads(CreateGraph(false));
        payloads[1] = STNodeSavedState.Write(MissingModel, MissingType, invalidState.Properties);
        using var output = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(output, payloads, [], 10, 10, 1);
        Assert.ThrowsAny<InvalidDataException>(() => container.LoadCanvas(output.ToArray()));
        Assert.Equal(original, container.Nodes.Cast<STNode>());

        var knownInvalid = new InvalidKnownFixtureNode();
        knownInvalid.Create();
        using var invalidKnownData = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(invalidKnownData, [knownInvalid.GetSaveData()], [], 10, 10, 1);
        Assert.ThrowsAny<InvalidDataException>(() => container.LoadCanvas(invalidKnownData.ToArray()));
        Assert.Equal(original, container.Nodes.Cast<STNode>());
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

public sealed class InvalidKnownFixtureNode : STNode
{
    public override void OnLoadNode(Dictionary<string, byte[]> data) => throw new InvalidOperationException("Synthetic known-node load failure.");
}
