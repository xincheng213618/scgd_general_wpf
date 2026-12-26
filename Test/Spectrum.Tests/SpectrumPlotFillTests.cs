using ColorVision.ImageEditor.Draw;
using ScottPlot;
using ScottPlot.Plottables;
using System.IO;

namespace Spectrum.Tests;

public class SpectrumPlotFillTests
{
    private sealed record Row(float[] Samples, bool Flux, int Revision = 0);

    [Fact]
    public void ComparisonIsViewOwnedAndNeverMixesDifferentAbsoluteUnits()
    {
        var series = new SpectrumPlotSeries<Row>();
        var secondView = new SpectrumPlotSeries<Row>();
        var normal = new Row([1, .5f, -.25f], false);
        var flux = new Row([.4f, 1, .2f], true);
        var other = new Row([.2f, .3f, 1], false);
        Row[] all = [normal, flux, other];
        static SpectrumPlotData Read(Row row) => new(row.Samples, 500, 1, 2, row.Flux, row.Revision);
        Plot relative = new(), absolute = new(), separate = new();

        Assert.Equal(0, series.Draw(relative, normal, all, Read, false, Colors.Black, null));
        Assert.Equal(3, relative.PlottableList.Count);
        Assert.Equal(1, series.Draw(absolute, normal, all, Read, true, Colors.Black, null));
        Assert.Empty(relative.PlottableList);
        Assert.Equal(2, absolute.PlottableList.Count);
        var selected = Assert.IsType<Scatter>(absolute.PlottableList.Last());
        var comparison = Assert.IsType<Scatter>(absolute.PlottableList.First());
        Assert.NotEqual((comparison.Color, comparison.LineWidth), (selected.Color, selected.LineWidth));
        Assert.Equal(new double[] { 2, 1, -.5 }, selected.Data.GetScatterPoints().Select(p => p.Y));

        secondView.Draw(separate, normal, null, Read, true, Colors.Black, null);
        Assert.NotSame(selected, Assert.Single(separate.PlottableList));
        Assert.Equal(2, series.Draw(absolute, flux, all, Read, true, Colors.Black, null));
        Assert.Single(absolute.PlottableList);
        series.Clear();
        Assert.Empty(absolute.PlottableList);
        Assert.Single(separate.PlottableList);
        Assert.Equal("W/nm", SpectrumPlotData.AbsoluteUnit(true));
        Assert.Equal("W/(sr·m²·nm)", SpectrumPlotData.AbsoluteUnit(false));
    }

    [Fact]
    public void RegeneratedSampleBufferInvalidatesTheViewCache()
    {
        var series = new SpectrumPlotSeries<Row>();
        var result = new Row([1, .5f], false);
        int revision = 0;
        SpectrumPlotData Read(Row row) => new(row.Samples, 500, 1, 2, false, revision);
        Plot plot = new();
        series.Draw(plot, result, null, Read, false, Colors.Black, null);
        var first = Assert.Single(plot.PlottableList);
        series.Draw(plot, result, null, Read, false, Colors.Black, null);
        Assert.Same(first, Assert.Single(plot.PlottableList));
        result.Samples[0] = .25f;
        revision++;
        series.Draw(plot, result, null, Read, false, Colors.Black, null);
        var regenerated = Assert.IsType<Scatter>(Assert.Single(plot.PlottableList));
        Assert.NotSame(first, regenerated);
        Assert.Equal(.25, regenerated.Data.GetScatterPoints().First().Y);
    }


    [Fact]
    public void GradientFillRetainsOriginalResolutionAndReplacesPreviousFrame()
    {
        Plot plot = new();
        double[] xs = Enumerable.Range(0,4001).Select(i => 380+i*0.1).ToArray();
        double[] ys = xs.Select(w => 0.001+Math.Exp(-Math.Pow((w-546.1)/0.15,2))).ToArray();
        var curve = plot.Add.Scatter(xs,ys);
        SpectrumPlotStyle.AddFill(plot,curve,_=>Colors.Green);
        Assert.Equal(2,plot.PlottableList.Count);
        var fill = plot.PlottableList.OfType<Scatter>().Single(item=>item!=curve);
        Assert.Equal(xs.Length,fill.Data.GetScatterPoints().Count);
        Assert.Equal(ys.Max(),fill.Data.GetScatterPoints().Max(p=>p.Y));
        SpectrumPlotStyle.AddFill(plot,curve,_=>Colors.Red);
        Assert.Equal(2,plot.PlottableList.Count);
        SpectrumPlotStyle.ClearFill(plot);
        Assert.Same(curve,Assert.Single(plot.PlottableList));
    }

    [Fact]
    public void FillClipsNegativeCrossingsAndVisibleBandWithoutChangingMeasurements()
    {
        Plot plot=new();
        double[] ys=[-1,1,1,1];
        var curve=plot.Add.Scatter(new double[]{370,390,770,790},ys);
        SpectrumPlotStyle.AddFill(plot,curve,_=>Colors.Blue);
        var fill=plot.PlottableList.OfType<Scatter>().Single(item=>item!=curve);
        var points=fill.Data.GetScatterPoints();
        Assert.Equal(new Coordinates(380,0),points[0]);
        Assert.Equal(new Coordinates(780,1),points[^1]);
        Assert.All(points,p=>Assert.True(p.Y>=0 && p.X>=380 && p.X<=780));
        Assert.Equal(-1,ys[0]);
        plot.Axes.SetLimits(400,700,0,2);
        var limits=plot.Axes.GetLimits();
        SpectrumPlotStyle.ApplyTheme(plot,true);
        Assert.Equal(limits,plot.Axes.GetLimits());
        SpectrumPlotStyle.ClearFill(plot);
        Assert.Same(curve,Assert.Single(plot.PlottableList));
    }

    [Fact]
    public void MissingSamplesBreakFillAndPaletteKeepsShortBandsAtTheirWavelength()
    {
        Plot plot=new();
        var curve=plot.Add.Scatter(new double[]{420,421,422,423,424,425},new double[]{1,1,double.NaN,1,1,1});
        SpectrumPlotStyle.AddFill(plot,curve,w=>new Color((byte)(w-380),0,0));
        Assert.Equal(3,plot.PlottableList.Count);
        foreach(var fill in plot.PlottableList.OfType<Scatter>().Where(item=>item!=curve))
        {
            Assert.Equal(380,fill.ColorPositions[0].Position);
            Assert.Equal(780,fill.ColorPositions[^1].Position);
            Assert.All(fill.Data.GetScatterPoints(),p=>Assert.True(double.IsFinite(p.Y)));
        }
    }
}
