using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Views;
using Newtonsoft.Json;

namespace ColorVision.UI.Tests;

public sealed class SmuScanValueDecodeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalScanKeepsEverySampleAndPlotsMilliamps(bool wrapped)
    {
        const string voltages = "[1,-2.25,9.007199254740992E15,-0.0]";
        const string currents = "[0.003,2.25E-4,-0.001,0.0]";
        var view = new ViewResultSMU(new SmuScanModel
        {
            IsSourceV = true,
            VResult = wrapped ? JsonConvert.SerializeObject(voltages) : voltages,
            IResult = wrapped ? JsonConvert.SerializeObject(currents) : currents
        });

        Assert.Equal(new double[] { 1, -2.25, 9007199254740992d, -0d }, view.VList);
        Assert.Equal(long.MinValue, BitConverter.DoubleToInt64Bits(view.VList[^1]));
        Assert.Equal(new double[] { 0.003, 0.000225, -0.001, 0 }, view.IList);
        Assert.Equal(view.IList.Select(value => value * 1000), view.SMUDatas.Select(value => value.Current));
    }

    [Fact]
    public void LegacyCoercionsAndNonFiniteValuesStillDecode()
    {
        double[] numbers = SmuScanModel.ReadValues("""[010,/* legacy */ "2.5",9223372036854775809,NaN,"Infinity"]""");
        Assert.Equal(5, numbers.Length);
        Assert.Equal(8, numbers[0]);
        Assert.Equal(2.5, numbers[1]);
        Assert.Equal(9223372036854775808d, numbers[2]);
        Assert.True(double.IsNaN(numbers[3]));
        Assert.Equal(double.PositiveInfinity, numbers[4]);
    }

    [Theory]
    [InlineData("[1, 2")]
    [InlineData("[1, 2] [3]")]
    [InlineData("[1, 2, true]")]
    public void InvalidScanDoesNotReturnAPartialVector(string json)
    {
        Assert.ThrowsAny<JsonException>(() => SmuScanModel.ReadValues(json));
    }
}
