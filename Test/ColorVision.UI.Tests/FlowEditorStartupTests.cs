using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Themes;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ColorVision.UI.Tests;

public sealed class FlowEditorStartupTests
{
    [Fact]
    public void MatchingThemeReusesOnlyBaseResourcesAndAnIndependentPaletteStaysLocal()
    {
        WpfTestHost.Invoke(() =>
        {
            var appResources = Application.Current.Resources.MergedDictionaries;
            var host = new ThemeResourceDictionary();
            var overrides = host.MergedDictionaries[^1];
            var background = host["GlobalBackground"];
            appResources.Insert(0, host);
            try
            {
                var settings = new FlowEditorSettings { ThemeMode = FlowEditorThemeMode.Light };
                var defaults = host.MergedDictionaries.SkipLast(1).ToArray();
                void AssertSharedDefaults(ResourceDictionary palette)
                {
                    Assert.Equal(defaults.Length, palette.MergedDictionaries.Count);
                    for (int i = 0; i < defaults.Length; i++)
                        Assert.Same(defaults[i], palette.MergedDictionaries[i]);
                }
                var style = host["CV.Button.WorkspaceIcon"];
                Assert.NotNull(style);
                using (var canvas = new FlowEditorCanvas(settings))
                {
                    var light = Assert.Single(canvas.Resources.MergedDictionaries);
                    AssertSharedDefaults(light);
                    Assert.DoesNotContain(light.MergedDictionaries, item => ReferenceEquals(item, overrides));
                    Assert.NotSame(background, canvas.FindResource("GlobalBackground"));

                    settings.ThemeMode = FlowEditorThemeMode.Dark;
                    var dark = Assert.Single(canvas.Resources.MergedDictionaries);
                    Assert.Equal(ThemeManager.ResourceDictionaryDark.Concat(ThemeManager.ResourceDictionaryBase),
                        dark.MergedDictionaries.Select(dictionary => dictionary.Source.OriginalString));
                    Assert.DoesNotContain(dark.MergedDictionaries, dictionary => defaults.Contains(dictionary));

                    settings.CustomIsDark = false;
                    settings.SurfaceColor = Colors.LimeGreen;
                    settings.ThemeMode = FlowEditorThemeMode.Custom;
                    AssertSharedDefaults(Assert.Single(canvas.Resources.MergedDictionaries));
                    Assert.Equal(Colors.LimeGreen, Assert.IsType<SolidColorBrush>(canvas.FindResource("GlobalBackground")).Color);
                    Assert.Same(background, host["GlobalBackground"]);
                }

                Assert.Same(style, host["CV.Button.WorkspaceIcon"]);
                using (var next = new FlowEditorCanvas(new FlowEditorSettings { ThemeMode = FlowEditorThemeMode.Light }))
                    Assert.Same(style, next.FindResource("CV.Button.WorkspaceIcon"));

                overrides["GlobalBackground"] = Brushes.Magenta;
                using var independent = new FlowEditorCanvas(new FlowEditorSettings { ThemeMode = FlowEditorThemeMode.Light });
                Assert.NotSame(style, independent.FindResource("CV.Button.WorkspaceIcon"));
                Assert.NotSame(Brushes.Magenta, independent.FindResource("GlobalBackground"));
            }
            finally { appResources.Remove(host); }
        });
    }

    [Fact]
    public void GraphKeepsTheStepListUncreatedUntilFirstUseAndReusesItOnReturn()
    {
        WpfTestHost.Invoke(() =>
        {
            using var canvas = new FlowEditorCanvas(new FlowEditorSettings())
            {
                FlowViewPreferences = new(Path.Combine(Path.GetTempPath(), $"flow-graph-{Guid.NewGuid():N}.db"))
            };
            var surface = Assert.IsType<Grid>(canvas.FindName("FlowListSurface"));
            var selector = Assert.IsType<ToggleButton>(canvas.FindName("FlowViewSelector"));
            var step = new LocalPoiNode();
            step.Create();
            canvas.NodeEditor.Nodes.Add(step);
            canvas.ResetCanvasInteractionMode();
            canvas.SetExecutionReadOnly(true);
            canvas.SetExecutionReadOnly(false);
            canvas.UpdateFlowListColumnLayout();
            Assert.False(canvas.IsListView);
            Assert.Empty(surface.Children);
            var projection = FlowListProjection.Build(canvas.NodeEditor, includeRows: false);
            Assert.True(projection.CanShowList);
            Assert.Empty(projection.Rows);

            void SwitchView() => selector.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            SwitchView();
            Assert.True(canvas.IsListView);
            var layout = Assert.IsType<Grid>(Assert.Single(surface.Children));
            var list = Assert.IsType<ListBox>(layout.FindName("FlowStepsList"));
            Assert.Single(list.Items);
            Assert.Same(step, canvas.NodeEditor.ActiveNode);
            list.SelectedIndex = -1;
            Assert.Null(canvas.NodeEditor.ActiveNode);
            list.SelectedIndex = 0;
            Assert.Same(step, canvas.NodeEditor.ActiveNode);

            SwitchView();
            Assert.False(canvas.IsListView);
            Assert.Empty(list.Items);
            SwitchView();
            Assert.Same(layout, Assert.Single(surface.Children));
            Assert.Single(list.Items);
            Assert.Same(step, canvas.NodeEditor.Nodes[0]);
        });
    }

    [Fact]
    public void SavedListOpensImmediatelyAndUnsupportedGraphFallsBackToCanvas()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flow-list-{Guid.NewGuid():N}.db");
        try
        {
            WpfTestHost.Invoke(() =>
            {
                var preferences = new FlowDisplayPreferenceStore(path);
                preferences.Write("flow:test", showList: true);
                using var canvas = new FlowEditorCanvas(new FlowEditorSettings()) { FlowViewPreferences = preferences };
                canvas.SetFlowDocumentViewKey("flow:test");
                canvas.ResetCanvasInteractionMode();
                var surface = Assert.IsType<Grid>(canvas.FindName("FlowListSurface"));
                var layout = Assert.IsType<Grid>(Assert.Single(surface.Children));
                Assert.True(canvas.IsListView);
                Assert.Equal(Visibility.Visible, Assert.IsType<Button>(layout.FindName("AddFlowStepButton")).Visibility);

                for (int i = 0; i < 2; i++)
                {
                    var node = new LocalPoiNode();
                    node.Create();
                    canvas.NodeEditor.Nodes.Add(node);
                }
                canvas.ResetCanvasInteractionMode();
                Assert.False(canvas.IsListView);
                Assert.Equal(Visibility.Collapsed, surface.Visibility);
                Assert.Equal(Visibility.Visible, canvas.NodeEditor.Visibility);
                Assert.Equal(2, canvas.NodeEditor.Nodes.Count);
            });
        }
        finally { File.Delete(path); }
    }
}
