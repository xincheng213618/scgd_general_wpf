using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Process.OpticCenter;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProjectARVRPro.Tests;

public sealed class ProcessPickerTests
{
    [Fact]
    public void SearchingAndComparingTypesKeepsTheChosenDraftAndUpdatesThePreview()
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            var original = new DistortionProcess();
            original.Config.Key = "Distortion_W";
            var editor = new ProcessMetaEditWindow([], [new DistortionProcess(), new OpticCenterProcess(), new TrailingWidthProcess(),
                new DistortionDynamicProcess(), new OpticCenterDynamicProcess()],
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
                Assert.Single(cards.Items);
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
