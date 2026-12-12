using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using System.Windows;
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
}
