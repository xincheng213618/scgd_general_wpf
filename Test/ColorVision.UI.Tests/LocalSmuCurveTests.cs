using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Views;
using Newtonsoft.Json;

namespace ColorVision.UI.Tests;

public sealed class LocalSmuCurveTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LogYAxisKeepsRawReadingsAndBreaksAtNonPositiveOrInvalidMeasurements(bool currentAxis)
    {
        double[] ys = [0.001, 0, 10, -1, 100, double.NaN, double.PositiveInfinity];
        var points = ys.Select((y, index) => new SMUData
        {
            Voltage = currentAxis ? y : index,
            Current = currentAxis ? index : y
        }).ToArray();
        var coordinates = points.Select(point => ViewSMU.GetPlotCoordinates(point, currentAxis, true)).ToArray();
        Assert.Equal(7, coordinates.Length);
        foreach (int index in new[] { 0, 2, 4 })
        {
            Assert.Equal(index, coordinates[index].X);
            Assert.Equal(Math.Log10(ys[index]), coordinates[index].Y);
        }
        foreach (int index in new[] { 1, 3, 5, 6 })
        {
            Assert.True(double.IsNaN(coordinates[index].X));
            Assert.True(double.IsNaN(coordinates[index].Y));
        }
        Assert.Equal(ys, points.Select(point => currentAxis ? point.Voltage : point.Current));
        Assert.Equal(0, ViewSMU.GetPlotCoordinates(points[1], currentAxis, false).Y);
        Assert.Equal(-1, ViewSMU.GetPlotCoordinates(points[3], currentAxis, false).Y);
        var invalidX = new SMUData { Voltage = currentAxis ? 1 : double.NegativeInfinity, Current = currentAxis ? double.NegativeInfinity : 1 };
        Assert.True(double.IsNaN(ViewSMU.GetPlotCoordinates(invalidX, currentAxis, true).Y));
    }

    [Fact]
    public void ComplianceLimitedMeasurementDoesNotInventPlateauPoints()
    {
        double[] voltages = [1, 1.9, 1.8], currents = [0.005, 0.01, 0.008];
        var view = new ViewResultSMU(MeasurementType.Voltage, 100, voltages, currents);
        var points = view.SMUDatas.Select(point => ViewSMU.GetPlotCoordinates(point, currentAxis: false, logY: false)).ToArray();
        Assert.Equal(3, points.Length);
        Assert.Equal(voltages, points.Select(point => point.X));
        Assert.Equal(new double[] { 5, 10, 8 }, points.Select(point => point.Y));
        Assert.Same(voltages, view.VList);
        Assert.Same(currents, view.IList);
        Assert.Equal(voltages, view.SMUDatas.Select(point => point.Voltage));
        Assert.Equal(new double[] { 5, 10, 8 }, view.SMUDatas.Select(point => point.Current));
        Assert.Equal(new[] { 1, 2, 3 }, view.SMUDatas.Select(point => point.Index));
    }

    [Fact]
    public void HistoricalCurrentSourceKeepsChannelAndRawAmpsWhileDisplayingMilliamps()
    {
        double[] voltages = [1.9, 1.8], currents = [0.01, 0.02];
        var view = new ViewResultSMU(new SmuScanModel
        {
            ChannelType = SMUChannelType.B, IsSourceV = false, SrcBegin = 10, SrcEnd = 1000,
            VResult = JsonConvert.SerializeObject(voltages), IResult = JsonConvert.SerializeObject(currents)
        });
        Assert.Equal(SMUChannelType.B, view.ChannelType);
        Assert.Equal(MeasurementType.Current, view.MeasurementType);
        var points = view.SMUDatas.Select(point => ViewSMU.GetPlotCoordinates(point, currentAxis: true, logY: false)).ToArray();
        Assert.Equal(new double[] { 10, 20 }, points.Select(point => point.X));
        Assert.Equal(voltages, points.Select(point => point.Y));
        Assert.Equal(currents, view.IList);
        Assert.Equal(new double[] { 10, 20 }, view.SMUDatas.Select(point => point.Current));
    }

    [Fact]
    public void ScanAndSinglePointShowTheSameTwelveMilliampMeasurementWithoutChangingRawUnits()
    {
        var scan = new ViewResultSMU(MeasurementType.Voltage, 5, [1.9], [0.012]);
        var point = new ViewResultSMU(new SMUResultModel { IsSourceV = true, VResult = 1.9f, IResult = 12 });
        Assert.Equal(12, Assert.Single(scan.SMUDatas).Current);
        Assert.Equal(12, Assert.Single(point.SMUDatas).Current);
        Assert.Equal(scan.LastCurrent, point.LastCurrent);
        Assert.Equal(1, Assert.Single(point.SMUDatas).Index);
        Assert.False(point.HasCurve);
        Assert.False(scan.HasCurve);
        Assert.Null(scan.ProtectionLimit);
        Assert.Equal(new double[] { 0.012 }, scan.IList);
        Assert.Equal(new double[] { 12 }, point.IList);
        scan.Gen();
        point.Gen();
        Assert.Equal(12, ViewSMU.GetPlotCoordinates(Assert.Single(scan.SMUDatas), currentAxis: false, logY: false).Y);
        Assert.Equal(12, ViewSMU.GetPlotCoordinates(Assert.Single(point.SMUDatas), currentAxis: false, logY: false).Y);
    }
}
