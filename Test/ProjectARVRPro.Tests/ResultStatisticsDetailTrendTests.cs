using ScottPlot;
using ScottPlot.Plottables;

namespace ProjectARVRPro.Tests;

public sealed class ResultStatisticsDetailTrendTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(10_000)]
    public void DetailPlotKeepsEveryEventAndItsCumulativeStep(int count)
    {
        DateTime from = new(2026, 11, 28);
        DateTime to = from.AddDays(1);
        ResultStatisticsTrendPoint[] points = Enumerable.Range(0, count)
            .Select(index => new ResultStatisticsTrendPoint
            {
                Time = from.AddMilliseconds(index / 2),
                TotalCount = 1,
                AverageCtMilliseconds = index == 1 ? double.NaN : (index + 1) * 300d,
            })
            .ToArray();
        var plot = new Plot();

        CycleTimeStatisticsWindow.RenderHomeDetailTrend(plot, points, ResultStatisticsPeriodMode.Day, from, to);

        Scatter[] curves = plot.GetPlottables().OfType<Scatter>().ToArray();
        Assert.Equal(2, curves.Length);
        var stems = curves[0].Data.GetScatterPoints();
        var cumulative = curves[1].Data.GetScatterPoints();
        Assert.Equal(count * 3, stems.Count);
        Assert.Equal(count * 2 + 2, cumulative.Count);
        Assert.Equal(count > 5_000 ? 0.6f : 1f, curves[0].LineWidth);
        Assert.Same(plot.Axes.Right, curves[1].Axes.YAxis);
        Assert.Equal(new Coordinates(from.ToOADate(), 0), cumulative[0]);
        Assert.Equal(new Coordinates(to.ToOADate(), count), cumulative[^1]);
        for (int index = 0; index < count; index++)
        {
            double time = points[index].Time.ToOADate();
            int stemOffset = index * 3;
            Assert.Equal(new Coordinates(time, 0), stems[stemOffset]);
            Assert.Equal(time, stems[stemOffset + 1].X);
            Assert.Equal(points[index].AverageCtMilliseconds / 1000d, stems[stemOffset + 1].Y);
            Assert.True(double.IsNaN(stems[stemOffset + 2].X));
            Assert.True(double.IsNaN(stems[stemOffset + 2].Y));

            int cumulativeOffset = index * 2 + 1;
            Assert.Equal(new Coordinates(time, index), cumulative[cumulativeOffset]);
            Assert.Equal(new Coordinates(time, index + 1), cumulative[cumulativeOffset + 1]);
        }
        Assert.Equal((points[^1].AverageCtMilliseconds / 1000d) * 1.15, plot.Axes.Left.Max);
        Assert.Equal(count * 1.05, plot.Axes.Right.Max);
    }
}
