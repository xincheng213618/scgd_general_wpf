using ColorVision.Common.NativeMethods;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ProjectARVRPro.Process.MTF.VRPartition;

namespace ProjectARVRPro.Tests;

public sealed class VRMtfPartitionCalculatorTests
{
    [Fact]
    public void NumberedGridUsesNaturalSlotsForShuffledPoints()
    {
        MTFItem[] points = Enumerable.Range(0, 25).Select(index => Point(index * 19 % 25 + 1)).ToArray();

        VRMtfPartitionViewTestResult result = VRMtfPartitionCalculator.Calculate(points, SmallGrid(), default);

        Assert.Equal(Enumerable.Range(1, 25).Select(index => $"P_{index}"), result.Items.Take(25).Select(item => item.Name));
        Assert.Equal(Enumerable.Range(1, 25).Select(index => index / 100d), result.Items.Take(25).Select(item => item.Value));
        Assert.Equal(0, result.PointRegions[12]);
        Assert.Equal(0.13, result.Items.Single(item => item.Name == "Region_A_Average").Value);
    }

    [Theory]
    [InlineData("P_0")]
    [InlineData("P_02")]
    [InlineData("P_26")]
    [InlineData("p_25")]
    [InlineData("Cell-25")]
    public void NoncanonicalGridsRetainWindowsNaturalOrder(string alternateName)
    {
        MTFItem[] points = Enumerable.Range(1, 25).Select(Point).ToArray();
        points[^1].name = alternateName;
        MTFItem[] naturallyOrdered = points.OrderBy(point => point.name, Comparer<string>.Create(Shlwapi.CompareLogical)).ToArray();

        VRMtfPartitionViewTestResult result = VRMtfPartitionCalculator.Calculate(points, SmallGrid(), default);

        Assert.Equal(naturallyOrdered.Select(point => point.name), result.Items.Take(25).Select(item => item.Name));
        Assert.Equal(naturallyOrdered[12].mtfValue!.Value, result.Items.Single(item => item.Name == "Region_A_Average").Value);
    }

    [Fact]
    public void DuplicateNumberStillUsesTheExistingDuplicateNameError()
    {
        MTFItem[] points = Enumerable.Range(1, 25).Select(Point).ToArray();
        points[^1].name = "P_1";

        var error = Assert.Throws<ArgumentException>(() => VRMtfPartitionCalculator.Calculate(points, SmallGrid(), default));

        Assert.Contains("点名称重复", error.Message);
    }

    private static MTFItem Point(int index) => new() { name = $"P_{index}", mtfValue = index / 100d };

    private static VRMtfPartitionProcessConfig SmallGrid() => new() { Size = 5, Center = 2, RA = 0.1, RB = 1, RC = 2.1, RD = 3 };
}
