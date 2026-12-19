using Conoscope.Core;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeCrossSectionWorkflowTests
{
    [Fact]
    public void MissingSourceNumbersRemainGapsForDerivedChannels()
    {
        var sample = new ConoscopeHorizontalVerticalSample(0, 0, 0, 120, 120, new(double.NaN, 20, 10), true);
        foreach (ExportChannel channel in new[] { ExportChannel.CieX, ExportChannel.CieY, ExportChannel.CieU, ExportChannel.CieV, ExportChannel.ColorDifference })
            Assert.True(double.IsNaN(ConoscopeHorizontalVerticalCrossSection.GetValue(sample, channel, default)));
        Assert.Equal(20d, ConoscopeHorizontalVerticalCrossSection.GetValue(sample, ExportChannel.Y, default));
        var infinite = sample with { Xyz = new ConoscopeXyzValue(10, double.PositiveInfinity, 10) };
        Assert.True(double.IsNaN(ConoscopeHorizontalVerticalCrossSection.GetValue(infinite, ExportChannel.Y, default)));
    }
}
