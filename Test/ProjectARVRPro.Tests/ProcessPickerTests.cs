using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.MTF.MTF048;
using ProjectARVRPro.Process.MTF.MTFH;
using ProjectARVRPro.Process.MTF.MTFHV;
using ProjectARVRPro.Process.MTF.MTFHV048;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.MTF.MTFV;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.W51;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ProjectARVRPro.Tests;

public sealed class ProcessPickerTests
{
    [Fact]
    public void Stripe048PickerNamesTheMeasurementAxisPerpendicularToTheInputStripes()
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            foreach (var option in ProcessTypeCatalog.CreateOptions([new MTFH048Process(), new MTFV048Process()]))
            {
                bool horizontal = option.Process is MTFH048Process;
                Assert.Contains(horizontal ? "竖条纹" : "横条纹", option.Capabilities);
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                    dc.DrawImage(option.InputPattern, new Rect(0, 0, 64, 40));
                var bitmap = new RenderTargetBitmap(64, 40, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var pixels = new int[40 * 64];
                bitmap.CopyPixels(pixels, 64 * 4, 0);
                bool variesAcross = Enumerable.Range(1, 62).Any(x => pixels[64 + x] != pixels[65]);
                bool variesDown = Enumerable.Range(1, 38).Any(y => pixels[64 * y + 1] != pixels[65]);
                Assert.Equal(horizontal, variesAcross);
                Assert.Equal(!horizontal, variesDown);
            }
        });
    }

    [Fact]
    public void MtfPickerKeepsMatchingDirectionsInOneRowAndOffersOneKeyedChessboard()
    {
        var editor = new ProcessMetaEditViewModel([],
            [new MTFVProcess(), new MTFH048Process(), new MTFHVProcess(), new MTFHV058Process(), new MTFV048Process(),
             new MTFHV048Process(), new MTFHProcess(), new ChessboardDynamicProcess(), new ChessboardProcess()],
            "MTF", "", new MTFH048Process(), true, true, true, ProcessMetaEditTarget.Process);

        Assert.Equal(3, editor.ProcessCardColumns);
        Assert.Equal(new[] { "MTF 048-HV", "MTF 048-H", "MTF 048-V", "MTF 058-HV", "MTF 058-H", "MTF 058-V", "MTF 0368-HV" },
            editor.VisibleProcesses.Select(item => item.DisplayName));
        editor.ProcessSearchText = "048";
        Assert.Equal(new[] { typeof(MTFHV048Process), typeof(MTFH048Process), typeof(MTFV048Process) },
            editor.VisibleProcesses.Select(item => item.Process.GetType()));
        editor.ProcessSearchText = "棋盘格";
        Assert.Equal(2, editor.ProcessCardColumns);
        var chessboard = Assert.IsType<ChessboardProcess>(Assert.Single(editor.VisibleProcesses).Process);
        Assert.Equal("Chessboard", chessboard.Config.GetOutputKey());
    }

    [Fact]
    public void AddingCrossToW51KeepsTheExistingRecipeAndDoesNotEditTheOriginalStep()
    {
        var original = new White51Process();
        original.SetProcessConfig("""
            {"Key":"W51","DrawFovOverlay":false,"SaveCsv":true,
             "RecipeConfig":{"HorizontalFieldOfViewAngle":{"Min":18,"Max":25,"Fix":1.2,"B":0.4},
                             "VerticalFieldOfViewAngle":{"Min":8,"Max":14},
                             "DiagonalFieldOfViewAngle":{"Min":22.5,"Max":24.5}}}
            """);
        var editor = new ProcessMetaEditViewModel([], [new White51Process(), new FieldOfViewCrossProcess()],
            "FOV", "White51_Test", original, true, true, true, ProcessMetaEditTarget.Process);
        editor.ProcessSearchText = "FindCross";
        editor.SelectedOption = Assert.Single(editor.VisibleProcesses);
        var draft = Assert.IsType<FieldOfViewCrossProcess>(editor.SelectedProcess);
        Assert.Equal("W51", draft.Config.Key);
        Assert.Equal("Optical_Center", draft.Config.CenterKey);
        Assert.True(draft.Config.SaveCsv);
        Assert.False(draft.Config.DrawFovOverlay);
        var recipe = draft.Config.RecipeConfig;
        Assert.Equal(18, recipe.HorizontalFieldOfViewAngle.Min);
        Assert.Equal(1.2, recipe.HorizontalFieldOfViewAngle.Fix);
        Assert.Equal(0.4, recipe.HorizontalFieldOfViewAngle.B);
        Assert.Equal(14, recipe.VerticalFieldOfViewAngle.Max);
        Assert.Equal(24.5, recipe.DiagonalFieldOfViewAngle.Max);
        recipe.HorizontalFieldOfViewAngle.Min = 3;
        Assert.Equal(18, original.Config.RecipeConfig.HorizontalFieldOfViewAngle.Min);
    }

    [Fact]
    public void SwitchingToCustomMtfOffersTheLayoutEditorAndPreservesTheDraftAcrossCards()
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            var original = new CustomMTFProcess();
            var editor = new ProcessMetaEditWindow([], [new MTFHV048Process(), new CustomMTFProcess()],
                "修改处理类型", process: original, isEdit: true, editTarget: ProcessMetaEditTarget.Process);
            var brushes = new ResourceDictionary { ["GlobalTextBrush"] = Brushes.Black };
            Application.Current.Resources.MergedDictionaries.Add(brushes);
            try
            {
                var cards = Assert.IsType<ListBox>(editor.FindName("ProcessCards"));
                var panel = Assert.IsAssignableFrom<DependencyObject>(editor.FindName("DraftProcessConfigPanel"));
                var preview = Assert.IsType<Image>(editor.FindName("ReferencePreview"));
                var marks = Assert.IsType<CheckBox>(editor.FindName("ShowMarks"));
                void Select<T>()
                {
                    cards.SelectedItem = cards.Items.Cast<ProcessTypeOption>().Single(option => option.Process is T);
                    editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                }
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                var draft = Assert.IsType<CustomMTFProcess>(editor.SelectedProcess);
                draft.Config.Fields = [new() { Center = true }];
                draft.Config.Direction = "V";
                Select<MTFHV048Process>();
                Select<CustomMTFProcess>();
                var summary = ViewHelper.FindVisualChild<CustomMTFPanel>(panel);
                Assert.NotNull(summary);
                Assert.True(Assert.IsType<Button>(summary.FindName("EditLayout")).IsEnabled);
                Assert.Same(draft, editor.SelectedProcess);
                Assert.Equal("MTF_V_Center_0F", Assert.Single(draft.Config.GetMetricKeys()));
                var marked = Assert.IsType<DrawingImage>(preview.Source);
                marks.IsChecked = false;
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Assert.NotSame(marked, Assert.IsType<DrawingImage>(preview.Source));
                Assert.Equal(22, original.Config.GetMetricKeys().Count());
            }
            finally
            {
                editor.Close();
                Application.Current.Resources.MergedDictionaries.Remove(brushes);
            }
        });
    }

    [Fact]
    public void SearchingAndComparingTypesKeepsTheChosenDraftAndUpdatesThePreview()
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            var original = new DistortionProcess();
            original.Config.Key = "Distortion_W";
            var editor = new ProcessMetaEditWindow([], [new DistortionProcess(), new OpticCenterProcess(), new TrailingWidthProcess(),
                new FieldOfViewCrossProcess(), new DistortionDynamicProcess(), new OpticCenterDynamicProcess()],
                "处理类型", process: original, isEdit: true, editTarget: ProcessMetaEditTarget.Process);
            var brushes = new ResourceDictionary { ["GlobalTextBrush"] = Brushes.Black };
            Application.Current.Resources.MergedDictionaries.Add(brushes);
            try
            {
                var search = Assert.IsType<TextBox>(editor.FindName("ProcessSearch"));
                var cards = Assert.IsType<ListBox>(editor.FindName("ProcessCards"));
                var preview = Assert.IsType<Image>(editor.FindName("ReferencePreview"));
                var marks = Assert.IsType<CheckBox>(editor.FindName("ShowMarks"));
                void Refresh() => editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Refresh();
                var first = Assert.IsType<DistortionProcess>(editor.SelectedProcess);
                first.Config.Key = "Distortion_G";
                var grid = preview.Source;
                Assert.NotNull(grid);
                search.Text = "拖尾";
                Refresh();
                Assert.Single(cards.Items);
                Assert.Null(editor.SelectedProcess);
                cards.SelectedIndex = 0;
                Refresh();
                var trailing = Assert.IsType<TrailingWidthProcess>(editor.SelectedProcess);
                var annotated = preview.Source;
                Assert.NotNull(annotated);
                Assert.NotSame(grid, annotated);
                marks.IsChecked = false;
                Refresh();
                Assert.NotNull(preview.Source);
                Assert.NotSame(annotated, preview.Source);
                search.Text = "拖尾X";
                Refresh();
                Assert.Empty(cards.Items);
                Assert.Null(editor.SelectedProcess);
                search.Clear();
                Refresh();
                Assert.Same(trailing, editor.SelectedProcess);
                Assert.Equal(ProcessTypeCatalog.DefectSubcategory, Assert.IsType<ProcessTypeOption>(cards.SelectedItem).Subcategory);

                search.Text = "no such process";
                Refresh();
                Assert.Empty(cards.Items);
                Assert.Null(editor.SelectedProcess);
                search.Clear();
                Refresh();
                Assert.Same(trailing, editor.SelectedProcess);
                search.Text = "光学中心";
                Refresh();
                var centers = cards.Items.Cast<ProcessTypeOption>().ToList();
                Assert.Equal(2, centers.Count);
                Assert.Contains(centers, option => option.Process is OpticCenterProcess);
                var combined = Assert.Single(centers, option => option.Process is FieldOfViewCrossProcess);
                Assert.Equal("FOV + 十字", combined.DisplayName);
                Assert.Equal(ProcessTypeCatalog.GeometrySubcategory, combined.Subcategory);
                foreach (string keyword in new[] { "FOV", "视场角", "十字", "FindCross" })
                {
                    search.Text = keyword;
                    Refresh();
                    Assert.Contains(combined, cards.Items.Cast<ProcessTypeOption>());
                }
                cards.SelectedItem = combined;
                Refresh();
                Assert.IsType<FieldOfViewCrossProcess>(editor.SelectedProcess);
                Assert.NotNull(combined.InputPattern);
                Assert.Same(combined.InputPattern, preview.Source);
                marks.IsChecked = true;
                Refresh();
                Assert.NotNull(combined.ReferenceImage);
                Assert.Same(combined.ReferenceImage, preview.Source);
                Assert.NotSame(combined.InputPattern, combined.ReferenceImage);
                search.Text = "畸变";
                Refresh();
                Assert.Single(cards.Items);
                cards.SelectedIndex = 0;
                Refresh();
                Assert.Equal("Distortion_G", Assert.IsType<DistortionProcess>(editor.SelectedProcess).Config.Key);
                Assert.Equal("Distortion_W", original.Config.Key);
            }
            finally
            {
                editor.Close();
                Application.Current.Resources.MergedDictionaries.Remove(brushes);
            }
        });
    }
}
