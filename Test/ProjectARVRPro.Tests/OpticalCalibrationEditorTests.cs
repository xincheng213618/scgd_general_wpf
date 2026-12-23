using ProjectARVRPro.Process.Calibration;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ProjectARVRPro.Tests;

public sealed class OpticalCalibrationEditorTests
{
    private static string NineRows(string row) => string.Join("\r\n", Enumerable.Repeat(row, 9)) + "\r\n";

    [Fact]
    public void PasteOrdersShuffledPointsAndRecognizesStripeDirectionsAndPercentColumns()
    {
        string table = "横线 (%)\t点号\t平均\t竖线\r\n"
            + string.Join("\r\n", Enumerable.Range(1, 9).Reverse().Select(i => $"{50 + i}\tP_{i}\t73％\t0.8{i}"));
        Assert.True(OpticalMtfClipboard.TryParse(table, false, out var points, out string error), error);
        Assert.Equal(9, points.Count);
        Assert.Equal(new OpticalMtfPoint(.81, .51, .73), points[0]);
        Assert.Equal(new OpticalMtfPoint(.89, .59, .73), points[8]);
    }

    [Fact]
    public void PasteSupportsTransposedMeasurementsAndOptionalAverage()
    {
        string table = "\t9\t8\t7\t6\t5\t4\t3\t2\t1\r\n"
            + "MTF_V\t59\t58\t57\t56\t55\t54\t53\t52\t51\r\n"
            + "MTF_H\t89%\t88\t87\t86\t85\t84\t83\t82\t81\r\n";
        Assert.True(OpticalMtfClipboard.TryParse(table, true, out var points, out string error), error);
        Assert.Equal(new OpticalMtfPoint(.81, .51), points[0]);
        Assert.Equal(new OpticalMtfPoint(.89, .59), points[8]);
    }

    [Theory]
    [InlineData("0.9\t.8", null)]
    [InlineData("0.9\t80%\t", null)]
    [InlineData("90%\t.8\t0.72", .72)]
    public void BareRowsKeepColumnOrderAndOnlyStoreTheSuppliedAverage(string row, double? average)
    {
        Assert.True(OpticalMtfClipboard.TryParse(NineRows(row), false, out var points, out string error), error);
        Assert.All(points, p => Assert.Equal(new OpticalMtfPoint(.9, .8, average), p));
    }

    [Fact]
    public void BarePointNumbersDoNotConflictWithNinePerfectHorizontalReferences()
    {
        string indexed = string.Join("\n", Enumerable.Range(1, 9).Select(i => $"{i}\t.8\t.7"));
        Assert.True(OpticalMtfClipboard.TryParse(indexed, false, out var points, out string error), error);
        Assert.All(points, p => Assert.Equal(new OpticalMtfPoint(.8, .7), p));
        Assert.True(OpticalMtfClipboard.TryParse(NineRows("1\t.8\t.7"), false, out points, out error), error);
        Assert.All(points, p => Assert.Equal(new OpticalMtfPoint(1, .8, .7), p));
    }

    [Fact]
    public void InvalidReferencesOrShapesNeverReturnAPartialCalibration()
    {
        string valid = NineRows("0.8\t0.77");
        string eight = string.Join("\n", Enumerable.Repeat("0.8\t0.77", 8));
        foreach (string invalid in new[]
        {
            eight, valid + "0.8\t0.77", "H\tH\n" + valid, "H\t其他\n" + valid, NineRows("P3\t.8\t.7"),
            NineRows("P0\t.8\t.7"), eight + "\n.8", eight + "\n\t.7", eight + "\n0\t.7",
            eight + "\n.8\t101%", eight + "\n.8\t90", eight + "\n.8\tNaN", eight + "\n-0.1\t.7"
        })
        {
            Assert.False(OpticalMtfClipboard.TryParse(invalid, false, out var points, out string error));
            Assert.NotEmpty(error);
            Assert.Empty(points);
        }
    }

    [Fact]
    public void DraftValidatesEditableRowsAndRetainsUnchangedUniformityExactly()
    {
        var source = new OpticalCalibration { Name = "W30", Uniformity = 0.29, FluxLumens = 2.5, Version = 4 };
        var draft = new OpticalCalibrationDraft(source);
        Assert.Equal("29", draft.Uniformity);
        Assert.Null(draft.Read(out var copy));
        Assert.True(copy.HasSameValues(source));
        draft.Rows[0].H = ".9";
        Assert.NotNull(draft.Read(out _));
        draft.SetPoints(Enumerable.Repeat(new OpticalMtfPoint(.9, .8), 9).ToList());
        draft.Rows[7].V = "72%";
        draft.Uniformity = "83.5";
        Assert.Null(draft.Read(out copy));
        Assert.Equal(.835, copy.Uniformity);
        Assert.Equal(.72, copy.Points[7].V);
        Assert.Equal(source.Id, copy.Id);
        Assert.Empty(source.Points);
        Assert.Equal(.29, source.Uniformity);
        draft.SetPoints([]);
        draft.Flux = "";
        Assert.Null(draft.Read(out copy));
        Assert.Empty(copy.Points);
        Assert.Null(copy.FluxLumens);
        draft.Uniformity = "";
        Assert.NotNull(draft.Read(out _));
    }

    [Fact]
    public void WindowHandlesExcelPasteFromAFieldAndSwitchingProfilesKeepsDraftsIsolated()
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            var original = new OpticalCalibration { Name = "A", FluxLumens = 12 };
            var other = new OpticalCalibration { Name = "B", Uniformity = .8 };
            var editor = new OpticalCalibrationWindow([original, other], original.Id);
            try
            {
                void Refresh() => editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                var name = Assert.IsType<TextBox>(editor.FindName("NameBox"));
                var list = Assert.IsType<ListBox>(editor.FindName("ProfileList"));
                var rows = Assert.IsType<ItemsControl>(editor.FindName("PointRows"));
                void Paste(string text)
                {
                    var data = new DataObject(DataFormats.UnicodeText, text);
                    var args = new DataObjectPastingEventArgs(data, false, DataFormats.UnicodeText);
                    name.RaiseEvent(args);
                    Assert.True(args.CommandCancelled);
                    Refresh();
                }
                Refresh();
                Assert.Equal("A", name.Text);
                Paste(NineRows("0.47\t0.56"));
                Assert.Equal("0.47", Assert.IsType<OpticalCalibrationDraft.PointRow>(rows.Items[0]).H);
                Paste(NineRows("0.88\t0"));
                Assert.Equal("0.47", Assert.IsType<OpticalCalibrationDraft.PointRow>(rows.Items[0]).H);
                list.SelectedIndex = 2;
                Refresh();
                Assert.Equal("B", name.Text);
                Assert.Empty(Assert.IsType<OpticalCalibrationDraft.PointRow>(rows.Items[0]).H);
                list.SelectedIndex = 1;
                Refresh();
                editor.AddButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Refresh();
                Assert.Empty(name.Text);
                editor.DiscardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Refresh();
                Assert.Equal("A", name.Text);
                Assert.Equal("0.56", Assert.IsType<OpticalCalibrationDraft.PointRow>(rows.Items[0]).V);
                Assert.Empty(original.Points);
                Assert.Empty(other.Points);
            }
            finally
            {
                editor.Close();
            }
        });
    }
}
