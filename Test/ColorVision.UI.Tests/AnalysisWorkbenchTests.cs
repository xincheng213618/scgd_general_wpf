using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI.Menus;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AnalysisWorkbenchTests
{
    [Fact]
    public void DraftsFollowTheViewAndNeverReplaceSpecializedEditors() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        SetImage(view);
        var menu = new ImageContextMenuComposer(view.EditorContext);
        var actions = menu.GetAnalysisActions().ToDictionary(a => a.Id);
        AnalysisWorkbenchSession session = new();
        var luminous = Assert.IsType<FindLuminousAreaOptions>(session.GetDraft(actions["FindLuminousAreaCorner"]));
        luminous.MinConfidence = .77;
        Assert.IsType<RingGhostMeasurementParameters>(session.GetDraft(actions[DisplayMetrologyIds.RingGhost.Value]));
        Assert.Null(session.GetDraft(actions[DisplayMetrologyIds.Eyebox.Value]));
        Assert.Null(session.GetDraft(actions[DisplayMetrologyIds.Binocular.Value]));
        Assert.Null(session.GetDraft(actions[DisplayMetrologyIds.RgbCrossRegistration.Value]));
        Assert.IsType<ColorVision.Core.SfrAnalysisOptions>(session.GetDraft(actions["SFR"]));

        SetImage(view);
        var next = menu.GetAnalysisActions().Single(a => a.Id == "FindLuminousAreaCorner");
        Assert.Same(luminous, session.GetDraft(next));
        Assert.NotSame(luminous, new AnalysisWorkbenchSession().GetDraft(next));
        var reset = Assert.IsType<FindLuminousAreaOptions>(session.GetDraft(next, reset: true));
        Assert.Equal(new FindLuminousAreaOptions().MinConfidence, reset.MinConfidence);
        Assert.Equal(.77, luminous.MinConfidence);
    });

    [Fact]
    public void SearchSelectsACompatibleEditorWithoutInvokingItAndClearInvalidatesResults() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        SetImage(view);
        Application.Current.Resources["GlobalTextBrush"] = Brushes.Black;
        var session = new AnalysisWorkbenchSession { SelectedId = "FindLuminousAreaCorner" };
        var window = new AnalysisWorkbenchPanel(view.EditorContext, session);
        try
        {
            window.SearchBox.Text = "mTf";
            Assert.Equal("StripeMtf.Local", session.SelectedId);
            Assert.Empty(session.Recent);
            window.SearchBox.Text = "RoiStatisticsRectangle";
            Assert.Equal("RoiStatisticsRectangle", session.SelectedId);
            Assert.Equal(SelectShapeType.Rectangle, AnalysisWorkbenchSession.Selection(session.SelectedId));
            window.SearchBox.Text = "no matching algorithm";
            Assert.False(window.RunButton.IsEnabled);
            Assert.False(window.ResetButton.IsEnabled);
            window.Results.Visibility = Visibility.Visible;
            window.ResultText.Text = "previous image";
            view.Clear();
            Assert.Empty(window.ResultText.Text);
            Assert.Equal(Visibility.Collapsed, window.Results.Visibility);
        }
        finally { window.Dispose(); }
    });

    private static void SetImage(ImageView view) => view.SetImageSource(
        new WriteableBitmap(32, 24, 96, 96, PixelFormats.Bgr24, null), false, false);

    [Fact]
    public void SelectionDoesNotInvokeToolsAndReadingsSurviveWindowCloseAndSameSourceRefresh() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        Application.Current.Resources["GlobalTextBrush"] = Brushes.Black;
        int invocations = 0;
        var providers = view.IEditorToolFactory.IIEditorToolContextMenus;
        providers.Clear();
        providers.Add(new TestProvider(() => invocations++));
        SetImage(view);
        using var panel = new AnalysisWorkbenchPanel(view.EditorContext, new());
        var first = new AnalysisWorkbenchWindow(view.ImageContentGrid, panel);
        panel.SearchBox.Text = "secondary";
        Assert.Equal("Secondary", panel.AlgorithmTitle.Text);
        Assert.Null(panel.Parameters.Content);
        Assert.Equal(0, invocations);

        panel.SearchBox.Text = "primary";
        Assert.NotNull(panel.Parameters.Content);
        Assert.Equal(0, invocations);
        using var host = new HwndSource(new HwndSourceParameters("Workbench test", 1240, 760)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = view };
        view.Measure(new Size(1240, 760));
        view.Arrange(new Rect(0, 0, 1240, 760));
        view.UpdateLayout();
        Assert.True(panel.RunButton.IsEnabled);
        panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, invocations);
        Assert.Equal("42.5", panel.ResultText.Text);
        panel.SearchBox.Text = "secondary";
        Assert.Empty(panel.ResultText.Text);
        panel.SearchBox.Text = "primary";
        Assert.Equal("42.5", panel.ResultText.Text);
        var viewport = view.Zoombox1.RenderSize;
        var zoom = view.Zoombox1.ContentMatrix;
        first.Close();
        Assert.Null(first.Content);
        view.NotifyImageSourceLoaded();
        var second = new AnalysisWorkbenchWindow(view.ImageContentGrid, panel);
        panel.Refresh();
        Assert.Same(panel, second.Content);
        Assert.Equal(viewport, view.Zoombox1.RenderSize);
        Assert.Equal(zoom, view.Zoombox1.ContentMatrix);
        Assert.Equal("42.5", panel.ResultText.Text);
        Assert.Equal(1, invocations);
        SetImage(view);
        Assert.Empty(panel.ResultText.Text);
        Assert.Equal(Visibility.Collapsed, panel.Results.Visibility);
        second.Close();
    });

    [Fact]
    public void FloatingWindowAlignsWithTheImageAndFitsTheSelectedMonitor()
    {
        var area = new Rect(-1920, -120, 1920, 1040);
        Assert.Equal(new Rect(-733, -50, 573, 649),
            AnalysisWorkbenchWindow.InitialBounds(new Point(-160, -50), 649, area));
        Assert.Equal(new Rect(-1920, -120, 573, 1040),
            AnalysisWorkbenchWindow.InitialBounds(new Point(-1890, 200), 1400, area));
        Assert.Equal(new Rect(0, 0, 480, 300),
            AnalysisWorkbenchWindow.InitialBounds(new Point(480, 25), 240, new Rect(0, 0, 480, 300)));
    }

    [Fact]
    public void MeasurementAndOverlayAreOwnedByTheReadingAndReleasedOnReplacement() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        SetImage(view);
        var editor = view.EditorContext;
        var action = new ImageContextMenuComposer(editor).GetAnalysisActions().Single(a => a.Id == "RoiStatisticsRectangle");
        var session = new AnalysisWorkbenchSession();
        var result = new AlgorithmResult
        {
            Artifacts = [
                new AlgorithmMeasurementArtifact("roi-statistics", [new("channel.mean", 12.5, "DN", 1)]),
                new AlgorithmOverlayArtifact("Test ROI", AlgorithmOverlayLifetime.Transient, [])
            ]
        };
        var measurement = new AnalysisWorkbenchMeasurement(editor, result, _ => throw new InvalidOperationException());
        session.Record(action, AnalysisWorkbenchMeasurement.Summary(result), false, measurement.ShowDetails, measurement);
        Assert.Contains($"{12.5:G8} DN", session.ResultFor(action)!.Text);
        Assert.False(result.IsDisposed);
        Assert.Contains(editor.ProcessingContext.AlgorithmOverlays.Snapshot(), a => a.Name == "Test ROI");
        session.Record(action, "updated", false, null);
        Assert.True(result.IsDisposed);
        Assert.DoesNotContain(editor.ProcessingContext.AlgorithmOverlays.Snapshot(), a => a.Name == "Test ROI");
        session.ClearResults();
        Assert.Null(session.ResultFor(action));
    });

    private sealed class TestProvider(Action invoked) : IIEditorToolContextMenu, IAnalysisWorkbenchProvider
    {
        public List<MenuItemMetadata> GetContextMenuItems() =>
        [
            new() { GuidId = "AlgorithmsCall", Header = "Analysis" },
            new() { GuidId = "primary", Header = "Primary", OwnerGuid = "AlgorithmsCall", Command = new RelayCommand(_ => invoked()) },
            new() { GuidId = "secondary", Header = "Secondary", OwnerGuid = "AlgorithmsCall", Command = new RelayCommand(_ => invoked()) }
        ];

        public AnalysisWorkbenchEditor? CreateWorkbenchEditor(string actionId) => actionId != "primary" ? null :
            new(new FindLuminousAreaOptions(), "Test", () => true, report =>
            {
                invoked();
                report("42.5", false, null);
                return Task.CompletedTask;
            });
    }
}
