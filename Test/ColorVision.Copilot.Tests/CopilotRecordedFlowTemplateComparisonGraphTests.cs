using ColorVision.Engine.Services.FlowDiagnostics;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotRecordedFlowTemplateComparisonGraphTests
{
    private static readonly Guid First = Guid.Parse("2b101433-e3d6-4cec-936d-1a6575d30001");
    private static readonly Guid Second = Guid.Parse("2b101433-e3d6-4cec-936d-1a6575d30002");
    private static readonly Guid Third = Guid.Parse("2b101433-e3d6-4cec-936d-1a6575d30003");
    private static readonly Guid Fourth = Guid.Parse("2b101433-e3d6-4cec-936d-1a6575d30004");
    private const string UnknownModel = "Uninstalled.RecordedComparison.Plugin";
    private const string UnknownType = "unavailable-plugin-type";

    [Fact]
    public void GuidAndExactPropertyNamesDefineChangesWithoutPublishingValuesOrFingerprints()
    {
        const string beforeSecret = "PRIVATE_BEFORE_VALUE";
        const string afterSecret = "PRIVATE_AFTER_VALUE";
        var baseline = Canvas([Node(Third, edit: properties => properties["RemovedNodeField"] = Bytes("PRIVATE_REMOVED_VALUE")),
            Node(Second, edit: properties =>
            {
                properties["Keep"] = [1];
                properties["Changed"] = Bytes(beforeSecret);
                properties["SameLength"] = [10, 20];
                properties["Removed"] = Bytes("PRIVATE_REMOVED_FIELD_VALUE");
                properties["Case"] = [2];
            }), Node(First)]);
        var current = Canvas([Node(Second, model: "Another.Uninstalled.Model", type: "another-unavailable-type", edit: properties =>
            {
                properties["Keep"] = [1];
                properties["Changed"] = Bytes(afterSecret);
                properties["SameLength"] = [10, 21];
                properties["Added"] = Bytes("PRIVATE_ADDED_FIELD_VALUE");
                properties["case"] = [2];
            }), Node(Fourth, edit: properties => properties["NewNodeField"] = Bytes("PRIVATE_ADDED_VALUE")), Node(First)]);

        var result = RecordedFlowTemplateComparer.Compare(baseline, current, CancellationToken.None);

        Assert.Equal(new[] { Second, Third, Fourth }, result.NodeChanges.Select(change => change.NodeId));
        var modified = result.NodeChanges[0];
        Assert.Equal("modified", modified.Kind);
        Assert.True(modified.ModelChanged);
        Assert.True(modified.TypeChanged);
        Assert.Equal(UnknownModel, modified.Baseline!.ModelKey);
        Assert.Equal("Another.Uninstalled.Model", modified.Current!.ModelKey);
        Assert.Equal(new[] { "Added", "case" }, modified.AddedProperties);
        Assert.Equal(new[] { "Case", "Removed" }, modified.RemovedProperties);
        Assert.Equal(new[] { "Changed", "SameLength" }, modified.ChangedProperties);
        var removed = result.NodeChanges[1];
        Assert.Equal("removed", removed.Kind);
        Assert.Null(removed.Current);
        Assert.Contains("Guid", removed.RemovedProperties);
        Assert.Contains("RemovedNodeField", removed.RemovedProperties);
        var added = result.NodeChanges[2];
        Assert.Equal("added", added.Kind);
        Assert.Null(added.Baseline);
        Assert.Contains("Guid", added.AddedProperties);
        Assert.Contains("NewNodeField", added.AddedProperties);
        Assert.False(result.SameRecordedBytes);
        Assert.True(result.ConnectionsComparable);
        Assert.Empty(result.AddedEdges);
        Assert.Empty(result.RemovedEdges);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("PRIVATE_", json, StringComparison.Ordinal);
        foreach (var secret in new[] { beforeSecret, afterSecret })
        {
            var fingerprint = Convert.ToHexString(SHA256.HashData(Bytes(secret)));
            Assert.DoesNotContain(fingerprint, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("missing-layout")]
    [InlineData("placeholder")]
    [InlineData("legacy-archive")]
    public void IdenticalLegacyBytesDoNotClaimThatConnectionsHaveBeenCompared(string kind)
    {
        var first = Node(First, includeLayout: kind != "missing-layout", edit: properties =>
        {
            if (kind == "placeholder") properties[STNodeSavedState.LegacyPlaceholderKey] = [];
            if (kind == "legacy-archive") properties["__STNode.LegacyConnections"] = Bytes("PRIVATE_ARCHIVE");
        });
        var content = Canvas([first, Node(Second)], kind == "missing-layout" ? [Pack(0, 1)] : []);

        var result = RecordedFlowTemplateComparer.Compare(content, content.ToArray(), CancellationToken.None);

        Assert.True(result.SameRecordedBytes);
        Assert.Empty(result.NodeChanges);
        Assert.False(result.ConnectionsComparable);
        Assert.Empty(result.AddedEdges);
        Assert.Empty(result.RemovedEdges);
        Assert.Null(result.ConnectionOrderChanged);
        Assert.DoesNotContain("PRIVATE_ARCHIVE", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public void BothEnvelopesMustPassTheExistingIntegrityBoundary(bool? invalidCurrent)
    {
        var valid = Canvas([Node(First)]);
        var corrupt = valid.ToArray();
        corrupt[^8] ^= 1;

        Assert.Throws<InvalidDataException>(() => RecordedFlowTemplateComparer.Compare(
            invalidCurrent == true ? valid : corrupt, invalidCurrent == false ? valid : corrupt, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComparisonDecodeKeepsTheInspectionPropertyBudgetOnBothSides(bool excessiveCurrent)
    {
        var valid = Canvas([Node(First)]);
        var excessive = Canvas([Node(First, edit: properties =>
        {
            for (var index = 0; index < 4096; index++) properties[$"P{index}"] = [];
        })]);

        Assert.Throws<InvalidDataException>(() => RecordedFlowTemplateComparer.Compare(
            excessiveCurrent ? valid : excessive, excessiveCurrent ? excessive : valid, CancellationToken.None));
    }

    [Fact]
    public void CancellationCannotBeBypassedByTheIdenticalByteShortcut()
    {
        var content = Canvas([Node(First)]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => RecordedFlowTemplateComparer.Compare(content, content, cancellation.Token));
    }

    private static byte[] Node(Guid id, string model = UnknownModel, string type = UnknownType,
        STNodePortLayout? layout = null, bool includeLayout = true, Action<Dictionary<string, byte[]>>? edit = null)
    {
        var properties = new Dictionary<string, byte[]> { ["Guid"] = id.ToByteArray() };
        if (includeLayout) properties[STNodeSavedState.PortLayoutKey] = JsonSerializer.SerializeToUtf8Bytes(layout ?? Layout("Saved node"));
        edit?.Invoke(properties);
        return STNodeSavedState.Write(model, type, properties);
    }

    private static STNodePortLayout Layout(string title) => new()
    {
        Title = title,
        Inputs = [new STNodeSavedPort { Name = "input", TypeName = "Uninstalled.PortType" }],
        Outputs = [new STNodeSavedPort { Name = "output", TypeName = "Uninstalled.PortType" }],
    };

    private static byte[] Canvas(IReadOnlyList<byte[]> nodes, IReadOnlyList<long>? connections = null)
    {
        using var stream = new MemoryStream();
        STNodeCanvasWriter.WriteRaw(stream, nodes, connections ?? [], 0, 0, 1);
        return stream.ToArray();
    }

    private static long Pack(int output, int input) => (long)output << 32 | unchecked((uint)input);

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
}
