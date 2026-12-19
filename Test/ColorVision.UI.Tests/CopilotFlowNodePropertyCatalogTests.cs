using FlowEngineLib;
using FlowEngineLib.Logical;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class CopilotFlowNodePropertyCatalogTests
{
    [Fact]
    public void DeclaredConditionNamesDriveTheRealDescriptorPreviewWithoutChangingTheCanvas()
    {
        FlowExecutionEditingTests.WithCopilotGraph((service, editor) =>
        {
            editor.LoadAssembly(typeof(ConditionBranchNode).Assembly);
            var node = new ConditionBranchNode();
            node.Create();
            editor.Nodes.Add(node);
            editor.SetActiveNode(node);
            var nodes = editor.Nodes.Cast<STNode>().ToArray();
            var canvas = editor.GetCanvasData();
            var revision = service.CaptureCopilotFlowSnapshot().Revision;
            var wasModified = editor.IsModified;

            var catalog = service.CaptureCopilotFlowNodeCatalog(nameof(ConditionBranchNode), 100);
            var type = Assert.Single(catalog.NodeTypes, item => item.RuntimeType == typeof(ConditionBranchNode).FullName);
            var source = Assert.Single(type.Properties, item => item.PropertyName == nameof(ConditionBranchNode.ConditionSource));
            Assert.Equal(new[] { "FlowStatus", "DataField" }, source.DeclaredEnumNames);
            Assert.Equal(typeof(STNodePropertyDescriptor).FullName, source.DescriptorType);
            Assert.False(source.IsFlagsEnum);
            Assert.Empty(source.BooleanStringCandidates);
            var comparison = Assert.Single(type.Properties, item => item.PropertyName == nameof(ConditionBranchNode.ConditionOperator));
            Assert.Equal(new[]
            {
                "Exists", "NotExists", "Equal", "NotEqual", "GreaterThan", "GreaterThanOrEqual",
                "LessThan", "LessThanOrEqual", "Contains", "NotContains",
            }, comparison.DeclaredEnumNames);
            var status = Assert.Single(type.Properties, item => item.PropertyName == nameof(ConditionBranchNode.ExpectedStatus));
            Assert.Equal(Enum.GetNames<FlowStatus>(), status.DeclaredEnumNames);
            Assert.Contains("Runing", status.DeclaredEnumNames);
            Assert.DoesNotContain("Running", status.DeclaredEnumNames);

            var preview = service.PreviewCopilotFlowNodePropertyChange(node.Guid.ToString(), source.PropertyName,
                Assert.Single(source.DeclaredEnumNames, name => name == "DataField"), revision);
            Assert.Equal(nameof(ConditionBranchNode.ConditionSource), preview.PropertyName);
            Assert.Equal("FlowStatus", preview.OldValue);
            Assert.Equal("DataField", preview.NewValue);
            Assert.Equal(FlowConditionSource.FlowStatus, node.ConditionSource);
            Assert.Throws<InvalidOperationException>(() => service.PreviewCopilotFlowNodePropertyChange(
                node.Guid.ToString(), source.PropertyName, "datafield", revision));

            Assert.Equal(nodes, editor.Nodes.Cast<STNode>().ToArray());
            Assert.Same(node, editor.ActiveNode);
            Assert.Equal(FlowConditionSource.FlowStatus, node.ConditionSource);
            Assert.Equal(canvas, editor.GetCanvasData());
            Assert.Equal(revision, service.CaptureCopilotFlowSnapshot().Revision);
            Assert.Equal(wasModified, editor.IsModified);
        });
    }
}
