#pragma warning disable CA1707
using ColorVision.Engine.FlowProcessing.Editor;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public class FlowExecutionNodeResolutionTests
{
    [Fact]
    public void StableIdentityCannotBeOverriddenByAnotherNodesNameOrPreferredInstance()
    {
        CVCommonNode target = CreateNode("Camera", "Target");
        CVCommonNode misleading = CreateNode("Camera", target.NodeID);

        Assert.Same(target, FlowExecutionNavigator.ResolveExecutionNode([target, misleading], target.NodeID, misleading));
        Assert.False(FlowExecutionNavigator.IsExecutionNodeNameMatch(misleading, target.NodeID));
        Assert.Null(FlowExecutionNavigator.ResolveExecutionNode([misleading], target.NodeID, misleading));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalIdentityMissingFromCanvasDoesNotFocusAReplacementWithTheSameName(bool malformedId)
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor { LimitCanvasToContentBounds = false };
            CVCommonNode current = CreateNode("Camera", "CameraA");
            CVCommonNode replacement = CreateNode("Algorithm", "OriginalName");
            current.Create(); replacement.Create();
            editor.Nodes.AddRange([current, replacement]);
            editor.SetActiveNode(current);

            var navigator = new FlowExecutionNavigator(editor);
            string removedId = malformedId ? replacement.NodeName : Guid.NewGuid().ToString();
            Assert.False(navigator.TryFocusExecutionNode(removedId, "Algorithm.OriginalName"));
            Assert.Same(current, editor.ActiveNode);
            Assert.Equal([current], editor.GetSelectedNode());
        });
    }

    [Fact]
    public void NavigationUsesStableIdentityAfterRenameAndOnlyUniqueNamesForLegacyRecords()
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor { LimitCanvasToContentBounds = false, EnableHistory = true };
            CVCommonNode first = CreateNode("Camera", "Duplicate");
            CVCommonNode target = CreateNode("Camera", "Renamed");
            CVCommonNode second = CreateNode("Camera", "Duplicate");
            foreach (CVCommonNode node in new[] { first, target, second }) { node.Create(); editor.Nodes.Add(node); }
            editor.SetActiveNode(first);
            second.SetSelected(true, false);
            editor.ClearHistory();
            var navigator = new FlowExecutionNavigator(editor);

            Assert.True(navigator.TryFocusExecutionNode(target.NodeID, "Camera.OldName"));
            Assert.Same(target, editor.ActiveNode);
            Assert.Equal([target], editor.GetSelectedNode());
            Assert.False(editor.IsModified);

            Assert.False(navigator.TryFocusExecutionNode(null, "Camera.Duplicate"));
            Assert.Same(target, editor.ActiveNode);
            Assert.True(navigator.TryFocusExecutionNode(null, "Camera.Renamed"));
            Assert.Same(target, editor.ActiveNode);
            Assert.False(editor.IsModified);
        });
    }

    [Fact]
    public void FailedAction_CarriesStableNodeIdToFlowCompletionData()
    {
        var action = new CVStartCFC("serial");

        action.Failed("failed", "PG.GECS.SVR.PG.Default", DateTime.Now, "node-id");

        Assert.True(action.TryFinish());
        Assert.Equal("node-id", action.TerminalResult.ErrorNodeId);
    }

    private static CVCommonNode CreateNode(string title, string nodeName)
    {
        return new CVDeviceNode(title, "SVR", nodeName, string.Empty)
        {
            Title = title
        };
    }
}
