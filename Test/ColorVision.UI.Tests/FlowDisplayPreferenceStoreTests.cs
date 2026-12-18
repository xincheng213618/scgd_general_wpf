using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Templates.Flow;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace ColorVision.UI.Tests;

public sealed class FlowDisplayPreferenceStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticReadStartsOnGraphEvenWithLegacyListPreferences(bool legacyDatabase)
    {
        const string documentKey = "flow:upgrade";
        string path = Path.Combine(Path.GetTempPath(), $"flow-display-{Guid.NewGuid():N}.db");
        try
        {
            if (legacyDatabase)
            {
                using var oldConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                oldConnection.Open();
                using var oldCommand = oldConnection.CreateCommand();
                oldCommand.CommandText = """
                    CREATE TABLE flow_view_preferences (document_key TEXT PRIMARY KEY, list_view INTEGER NOT NULL);
                    INSERT INTO flow_view_preferences(document_key, list_view) VALUES($document, 1);
                    """;
                oldCommand.Parameters.AddWithValue("$document", documentKey);
                oldCommand.ExecuteNonQuery();
            }

            var store = new FlowDisplayPreferenceStore(path);
            Assert.Equal(((bool?)null, true), store.Read(documentKey));
            Assert.Equal(legacyDatabase, File.Exists(path));

            store.Write(documentKey, showList: true);
            var reopened = new FlowDisplayPreferenceStore(path);
            Assert.Equal(((bool?)true, true), reopened.Read(documentKey));

            Assert.True(store.TryResetAll(useGraphByDefault: false));
            Assert.Equal(((bool?)null, false), reopened.Read(documentKey));
            reopened.Write(documentKey, showList: false);
            Assert.Equal(((bool?)false, false), store.Read(documentKey));

            Assert.True(reopened.TryResetAll(useGraphByDefault: true));
            Assert.Equal(((bool?)null, true), store.Read(documentKey));

            if (legacyDatabase)
            {
                using var oldConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                oldConnection.Open();
                using var oldCommand = oldConnection.CreateCommand();
                oldCommand.CommandText = "SELECT list_view FROM flow_view_preferences WHERE document_key = $document";
                oldCommand.Parameters.AddWithValue("$document", documentKey);
                Assert.Equal(1L, oldCommand.ExecuteScalar());
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SimpleWorkflowOpensInNodeGraphAndRemembersAnExplicitListChoice()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flow-view-canvas-{Guid.NewGuid():N}.db");
        try
        {
            WpfTestHost.Invoke(() =>
            {
                using var canvas = new FlowEditorCanvas(new FlowEditorSettings()) { FlowViewPreferences = new(path) };
                var step = new LocalPoiNode();
                step.Create();
                canvas.NodeEditor.Nodes.Add(step);
                Assert.True(FlowListProjection.Build(canvas.NodeEditor).PreferListByDefault);

                canvas.SetFlowDocumentViewKey("flow:example");
                canvas.ResetCanvasInteractionMode();
                Assert.False(canvas.IsListView);
                Assert.Equal(Visibility.Visible, canvas.NodeEditor.Visibility);

                var selector = Assert.IsType<ToggleButton>(canvas.FindName("FlowViewSelector"));
                selector.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(canvas.IsListView);

                canvas.SetFlowDocumentViewKey("flow:other");
                canvas.ResetCanvasInteractionMode();
                Assert.False(canvas.IsListView);
                canvas.SetFlowDocumentViewKey("flow:example");
                canvas.ResetCanvasInteractionMode();
                Assert.True(canvas.IsListView);
                Assert.Same(step, canvas.NodeEditor.Nodes[0]);
            });
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ServerTemplatePrefersTheResourceIdentityWhenOrderingChangesItsRowId()
    {
        var flow = new FlowParam { Id = 2, ResourceId = 45 };
        string? key = FlowDisplayPreferenceStore.TemplateKey(flow);
        Assert.NotNull(key);
        flow.Id = 22;
        Assert.Equal(key, FlowDisplayPreferenceStore.TemplateKey(flow));
    }
}
