using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor.Draw;
using Conoscope.Core;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeFocusToolbarTests
{
    [Fact]
    public Task YOnlyCanEditTheTemplateButCalculationWaitsForBothColorChannels() =>
        ConoscopeTestWorkspace.Run(() =>
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"conoscope-deferred-{Guid.NewGuid():N}.cvcie");
            try
            {
                ConoscopeDocumentTests.WriteSample(path, 0);
                using var view = new ConoscopeView();
                using var ribbon = new Presentation.Ribbon.ConoscopeRibbonState(view);
                view.State.ApplyFilterOnOpen = false;
                List<(bool Save, bool Calculate, bool Record)> states = [];
                ConoscopeTestWorkspace.Document(view).Changed += (_, change) =>
                {
                    if (change.Kind == ConoscopeDocumentChangeKind.InitialDisplayReady)
                        view.ImageView.ReplaceFocusCirclesFromPoiPoints([new PoiPoint(1, 1, "A", PoiShape.Circle, 1, 1, 8, 8)]);
                    states.Add((view.FocusTools.btnSaveFocusPoiTemplate.IsEnabled, view.FocusTools.btnCalculateFocusCircles.IsEnabled, ribbon.CanRecordFocus));
                };
                ConoscopeTestWorkspace.WaitForLoad(view, () => view.OpenConoscope(path));
                Assert.Equal([(true, false, false), (true, true, true)], states);
            }
            finally { System.IO.File.Delete(path); }
        });

    [Fact]
    public Task PanelsResolveTheirOwnIconsAndButtonStylesWithoutAnApplication() =>
        ConoscopeTestWorkspace.Run(() =>
        {
            using var view = new ConoscopeView();
            ContentControl[] buttons = [
                view.ReferencePlot.btnCaptureCurve, view.ReferencePlot.btnShowSnapshots, view.FocusTools.btnCircleFit,
                view.FocusTools.tglFocusCircleMode, view.FocusTools.btnCalculateFocusCircles, view.FocusTools.btnSaveFocusPoiTemplate
            ];
            foreach (var button in buttons)
            {
                Assert.NotNull(button.Style);
                Assert.NotNull(button.ContentTemplate);
            }
        });

    [Fact]
    public Task EditingOwnsThePointerAndRemembersOneToolAcrossChannelChanges() =>
        ConoscopeTestWorkspace.WithImage(view =>
        {
            var tools = view.FocusTools;
            var host = view.ImageView;
            Assert.False(tools.btnCircleFit.IsEnabled);
            Assert.False(tools.tglFocusCircleMode.IsEnabled);
            view.RefreshRenderingFromConfig();
            Assert.True(tools.btnCircleFit.IsEnabled);
            Assert.True(tools.tglFocusCircleMode.IsEnabled);
            Assert.False(tools.tglFocusCircleDrawTool.IsEnabled);
            Assert.False(tools.btnCalculateFocusCircles.IsEnabled);
            AssertMode(FocusCircleInteractionMode.Browse);

            tools.tglFocusCircleMode.IsChecked = true;
            AssertMode(FocusCircleInteractionMode.Select);
            tools.tglFocusCircleDrawTool.IsChecked = true;
            AssertMode(FocusCircleInteractionMode.Draw);
            tools.tglFocusCircleEraseTool.IsChecked = true;
            Assert.False(tools.tglFocusCircleDrawTool.IsChecked);
            AssertMode(FocusCircleInteractionMode.Erase);
            tools.tglFocusCircleDrawTool.IsChecked = true;
            Assert.False(tools.tglFocusCircleEraseTool.IsChecked);
            host.ReplaceFocusCirclesFromPoiPoints([new PoiPoint(1, 1, "A", PoiShape.Circle, 120, 120, 12, 12)]);
            var circle = Assert.Single(host.FocusCircles);
            Assert.True(tools.btnCalculateFocusCircles.IsEnabled);
            view.SetDisplayChannel(ExportChannel.X);
            Assert.Same(circle, Assert.Single(host.FocusCircles));
            AssertMode(FocusCircleInteractionMode.Draw);
            tools.tglFocusCircleMode.IsChecked = false;
            AssertMode(FocusCircleInteractionMode.Browse);
            tools.tglFocusCircleMode.IsChecked = true;
            AssertMode(FocusCircleInteractionMode.Draw);
            tools.tglFocusCircleDrawTool.IsChecked = false;
            AssertMode(FocusCircleInteractionMode.Select);

            host.ClearFocusCircles();
            Assert.False(tools.btnCalculateFocusCircles.IsEnabled);
            foreach (int index in new[] { 1, 2, 3 })
            {
                view.cbImageCoordinateSystem.SelectedIndex = index;
                AssertMode(FocusCircleInteractionMode.Browse);
                Assert.True(tools.btnCircleFit.IsEnabled);
                Assert.False(tools.tglFocusCircleMode.IsChecked);
                Assert.False(tools.tglFocusCircleMode.IsEnabled);
                Assert.False(tools.cbFocusPoiTemplate.IsEnabled);
                Assert.False(tools.btnSaveFocusPoiTemplate.IsEnabled);
            }
            view.cbImageCoordinateSystem.SelectedIndex = 0;
            Assert.True(tools.tglFocusCircleMode.IsEnabled);
            AssertMode(FocusCircleInteractionMode.Browse);

            void AssertMode(FocusCircleInteractionMode expected)
            {
                Assert.Equal(expected, host.InteractionMode);
                bool browsing = expected == FocusCircleInteractionMode.Browse;
                Assert.Equal(browsing, view.State.CoordinateAxis.IsInteractionEnabled);
                Assert.Equal(browsing ? ModifierKeys.None : ModifierKeys.Control, host.Viewport.ActivateOn);
            }
        });

    [Fact]
    public Task LeavingEditModeRespectsTheModelReferenceInteractionPreference() =>
        ConoscopeTestWorkspace.WithImage(view =>
        {
            view.RefreshRenderingFromConfig();
            view.CurrentModelProfile.CoordinateAxisParam.IsInteractionEnabled = false;
            view.ApplyCurrentModelDefaults(geometryChanged: false, refreshNow: true);
            Assert.False(view.State.CoordinateAxis.IsInteractionEnabled);
            view.FocusTools.tglFocusCircleMode.IsChecked = true;
            view.FocusTools.tglFocusCircleMode.IsChecked = false;
            Assert.False(view.State.CoordinateAxis.IsInteractionEnabled);
            Assert.Equal(ModifierKeys.None, view.ImageView.Viewport.ActivateOn);

            view.FocusTools.tglFocusCircleMode.IsChecked = true;
            view.CurrentModelProfile.CoordinateAxisParam.IsInteractionEnabled = true;
            view.ApplyCurrentModelDefaults(geometryChanged: false, refreshNow: true);
            Assert.False(view.State.CoordinateAxis.IsInteractionEnabled);
            view.FocusTools.tglFocusCircleMode.IsChecked = false;
            Assert.True(view.State.CoordinateAxis.IsInteractionEnabled);
        });

    [Fact]
    public Task SelectedCircleShowsTheMeasuredValueUntilSelectionIsCleared() =>
        ConoscopeTestWorkspace.WithImage(view =>
        {
            view.RefreshRenderingFromConfig();
            var host = view.ImageView;
            var tools = view.FocusTools;
            var editor = (DrawEditorContext)typeof(ConoscopeImageHost)
                .GetProperty("EditorContext", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;
            host.ReplaceFocusCirclesFromPoiPoints([new PoiPoint(1, 1, "P1", PoiShape.Circle, 120, 120, 20, 10)]);
            tools.tglFocusCircleMode.IsChecked = true;
            editor.SelectionVisual.SetRender(Assert.Single(host.FocusCircles));
            Assert.Equal(Visibility.Visible, tools.tbSelectedFocusPointInfo.Visibility);
            Assert.Contains("P1", tools.tbSelectedFocusPointInfo.Text);
            Assert.Contains("Y 1.000", tools.tbSelectedFocusPointInfo.Text);

            tools.tglFocusCircleMode.IsChecked = false;
            Assert.Null(host.SelectedFocusCircle);
            Assert.Equal(Visibility.Collapsed, tools.tbSelectedFocusPointInfo.Visibility);
            Assert.Empty(tools.tbSelectedFocusPointInfo.Text);
        });
}
