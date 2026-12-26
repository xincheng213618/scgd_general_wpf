using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Themes;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Repeat;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class RepeatRegionEditorTests
{
    // Decimal stepping must survive storage as doubles, including crossing zero and small/high-precision inputs.
    [Theory]
    [InlineData(-1.2, 0.2, new double[] { -1.2, -1, -0.8, -0.6, -0.4, -0.2, 0, 0.2, 0.4, 0.6 })]
    [InlineData(0.6, -0.2, new double[] { 0.6, 0.4, 0.2, 0, -0.2 })]
    [InlineData(-1e-28, 1e-28, new double[] { -1e-28, 0, 1e-28 })]
    [InlineData(1.2345678901234567, 1e-16, new double[] { 1.2345678901234567, 1.2345678901234568, 1.2345678901234569 })]
    public void DecimalFillPreservesExpectedStoredValues(double start, double increment, double[] expected)
    {
        var series = new RepeatParameterEditSeries(new RepeatParameterDefinition("Value", "Value", "", 0), expected.Length, null);
        series.Fill(0, expected.Length - 1, start, increment);
        Assert.Equal(expected.Select(BitConverter.DoubleToInt64Bits), series.Values.Select(BitConverter.DoubleToInt64Bits));
    }

    [Theory]
    [InlineData(1e-30, 1e-30)]
    [InlineData(1e30, 1e30)]
    [InlineData(7e28, 1e28)]
    public void FillRetainsDoubleRangeBeyondDecimal(double start, double increment)
    {
        var series = new RepeatParameterEditSeries(new RepeatParameterDefinition("Value", "Value", "", 0), 3, null);
        series.Fill(0, 2, start, increment);
        Assert.Equal(Enumerable.Range(0, 3).Select(index => start + index * increment), series.Values);
    }

    [Fact]
    public void WorkingArraysResizeTogetherAndOnlyApplyCommitsThem()
    {
        WpfTestHost.Invoke(() =>
        {
            var camera = new LocalCameraNode { ExpTime = 350, AvgCount = 2 };
            var spectrum = new LocalSpectrumNode { IntegralTime = 250, NumberOfAverage = 3 };
            camera.Create(); spectrum.Create();
            var session = new RepeatRegionEditSession([camera, spectrum], 3);
            var exposure = session.Nodes[0].Parameters.Single(parameter => parameter.Definition.Key == nameof(camera.ExpTime));
            Assert.Equal(new double[] { 350, 350, 350 }, exposure.Values);
            exposure.Fill(0, 2, 100, 50);
            session.Resize(5);
            Assert.Equal(new double[] { 100, 150, 200, 350, 350 }, exposure.Values);
            session.RemoveRounds([1, 3]);
            Assert.Equal(new double[] { 100, 200, 350 }, exposure.Values);
            Assert.All(session.Nodes.SelectMany(node => node.Parameters), parameter => Assert.Equal(3, parameter.Values.Length));
            Assert.Empty(camera.RepeatParameterValues);
            Assert.Empty(spectrum.RepeatParameterValues);
            session.Apply(Guid.NewGuid().ToString(), [camera, spectrum]);
            Assert.Equal(3, camera.RepeatCount);
            Assert.Equal(3, spectrum.RepeatCount);
            Assert.Equal(new double[] { 100, 200, 350 }, camera.RepeatParameterValues[nameof(camera.ExpTime)]);
            Assert.Equal(new double[] { 250, 250, 250 }, spectrum.RepeatParameterValues[nameof(spectrum.IntegralTime)]);
            Assert.Equal(350, camera.ExpTime);
            Assert.Equal(250, spectrum.IntegralTime);
        });
    }

    [Fact]
    public void InvalidBulkFillIsAtomicAndAutomaticExposureKeepsAverageEditable()
    {
        WpfTestHost.Invoke(() =>
        {
            var camera = new LocalCameraNode { IsAutoExp = true, AvgCount = 2 };
            camera.Create();
            var session = new RepeatRegionEditSession([camera], 3);
            var exposure = session.Nodes[0].Parameters.Single(parameter => parameter.Definition.Key == nameof(camera.ExpTime));
            var average = session.Nodes[0].Parameters.Single(parameter => parameter.Definition.Key == nameof(camera.AvgCount));
            Assert.False(exposure.Enabled);
            Assert.True(average.Enabled);
            Assert.Throws<InvalidOperationException>(() => average.Fill(0, 2, 2, -1));
            Assert.Equal(new double[] { 2, 2, 2 }, average.Values);
            Assert.Throws<InvalidOperationException>(() => session.RemoveRounds([0, 1, 2]));
            Assert.Equal(3, session.Count);
            Assert.Empty(camera.RepeatParameterValues);
            var smu = new LocalSmuNode();
            var limit = smu.GetRepeatParameters().Single(parameter => parameter.Key == nameof(smu.LimitValue));
            Assert.False(limit.TryValidate(0, out _));
        });
    }

    // Exercise actual WPF events: parameter toggles and repair operations must not discard cell drafts.
    [Fact]
    public void IvCsvImportPreservesFileOrderAndPerRowLimitsInTheWorkingCopy()
    {
        WithTheme(() =>
        {
            var camera = new LocalCameraNode { ExpTime = 350 };
            var firstSmu = new LocalSmuNode { MeasureValue = 2, LimitValue = 15 };
            var selectedSmu = new LocalSmuNode { Source = SourceType.Current_I, MeasureValue = 1, LimitValue = 5 };
            CVCommonNode[] nodes = [camera, firstSmu, selectedSmu];
            foreach (var node in nodes) node.Create();
            camera.SetRepeatParameterValues(new Dictionary<string, double[]> { [nameof(camera.ExpTime)] = [100, 200] });
            var window = new FlowRepeatRegionWindow(nodes, 2);
            try
            {
                var importOptions = (FrameworkElement)window.FindName("IvCsvImportOptions");
                Assert.Equal(Visibility.Collapsed, importOptions.Visibility);
                var grid = (DataGrid)window.FindName("ParameterGrid");
                var cameraRows = Assert.IsType<DataView>(grid.ItemsSource);
                cameraRows[0][nameof(camera.ExpTime)] = "125";

                ((ListBox)window.FindName("NodeList")).SelectedIndex = 2;
                Assert.Equal(Visibility.Visible, importOptions.Visibility);
                Assert.True(((Button)window.FindName("ImportIvCsvButton")).IsEnabled);

                using var csv = new StringReader("\uFEFFLimitValue,No,SrcValue\r\n10,90,\"0.5\"\r\n20,3,-0.25\r\n30,82,0.5\r\n");
                Assert.True(window.ImportIvCsv(csv));
                Assert.True(window.ValidateEdits());
                Assert.Equal(3, window.Session.Count);
                var importedRows = Assert.IsType<DataView>(grid.ItemsSource).Cast<DataRowView>();
                Assert.Equal(new[] { 1, 2, 3 }, importedRows.Select(row => (int)row["Round"]));
                Assert.Equal(new[] { "10", "20", "30" }, importedRows.Select(row => (string)row[nameof(selectedSmu.LimitValue)]));
                Assert.Equal(new double[] { 100, 200 }, camera.RepeatParameterValues[nameof(camera.ExpTime)]);
                Assert.Empty(firstSmu.RepeatParameterValues);
                Assert.Empty(selectedSmu.RepeatParameterValues);

                window.Session.Apply(Guid.NewGuid().ToString(), nodes);
                Assert.All(nodes, node => Assert.Equal(3, node.RepeatCount));
                Assert.Equal(new double[] { 125, 200, 350 }, camera.RepeatParameterValues[nameof(camera.ExpTime)]);
                Assert.Equal(new double[] { 2, 2, 2 }, firstSmu.RepeatParameterValues[nameof(firstSmu.MeasureValue)]);
                Assert.Equal(new double[] { 15, 15, 15 }, firstSmu.RepeatParameterValues[nameof(firstSmu.LimitValue)]);
                Assert.Equal(new[] { 0.5, -0.25, 0.5 }, selectedSmu.RepeatParameterValues[nameof(selectedSmu.MeasureValue)]);
                Assert.Equal(new double[] { 10, 20, 30 }, selectedSmu.RepeatParameterValues[nameof(selectedSmu.LimitValue)]);
                Assert.Equal(1, selectedSmu.MeasureValue);
                Assert.Equal(5, selectedSmu.LimitValue);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("Index,Voltage(V),Current(mA)\n1,0.5,10\n")]
    [InlineData("No,SrcValue,LimitValue\n")]
    [InlineData("No,SrcValue,LimitValue\n1,0.5,10\n2,invalid,10\n3,1.5,10\n")]
    [InlineData("No,SrcValue,LimitValue\n1,0.5,10\n2,1,0\n3,1.5,10\n")]
    public void InvalidIvCsvDoesNotChangeExistingRoundValues(string contents)
    {
        WithTheme(() =>
        {
            var smu = new LocalSmuNode();
            smu.Create();
            smu.SetRepeatParameterValues(new Dictionary<string, double[]>
            {
                [nameof(smu.MeasureValue)] = [1, 2],
                [nameof(smu.LimitValue)] = [10, 20]
            });
            var window = new FlowRepeatRegionWindow([smu], 2);
            try
            {
                var grid = (DataGrid)window.FindName("ParameterGrid");
                Assert.IsType<DataView>(grid.ItemsSource)[0][nameof(smu.MeasureValue)] = "4";
                using var csv = new StringReader(contents);

                Assert.False(window.ImportIvCsv(csv));
                Assert.NotEmpty(((TextBlock)window.FindName("ErrorText")).Text);
                Assert.Equal(2, window.Session.Count);
                var rows = Assert.IsType<DataView>(grid.ItemsSource);
                Assert.Equal(2, rows.Count);
                Assert.Equal("4", rows[0][nameof(smu.MeasureValue)]);
                Assert.True(window.ValidateEdits());
                Assert.Equal(new double[] { 4, 2 }, window.Session.Nodes[0].Parameters[0].Values);
                Assert.Equal(new double[] { 10, 20 }, window.Session.Nodes[0].Parameters[1].Values);
                Assert.Equal(new double[] { 1, 2 }, smu.RepeatParameterValues[nameof(smu.MeasureValue)]);
            }
            finally { window.Close(); }
        });
    }

    private static void WithTheme(Action action) => WpfTestHost.Invoke(() =>
    {
        var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Add(dictionary);
        try { action(); }
        finally { foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary); }
    });
}
