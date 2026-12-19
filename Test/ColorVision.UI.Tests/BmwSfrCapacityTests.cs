using ColorVision.Core;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class BmwSfrCapacityTests
{
    [Fact]
    public void LargeSearchAndMoreThan256RequestsKeepTheirOwnResultsAndGeometryChecks()
    {
        const int width = 8193, height = 2000;
        var pixels = GCHandle.Alloc(new byte[width * height], GCHandleType.Pinned);
        try
        {
            HImage image = new() { cols = width, rows = height, stride = width, depth = 8, channels = 1,
                pData = pixels.AddrOfPinnedObject(), isDispose = true };
            var regions = Enumerable.Range(0, 256).Select(i => new BmwSearchRegion($"R{i}", new(i, 0, 64, 64))).ToList();
            regions.Add(new("full", new(0, 0, width, height)));
            regions.Add(new("outside", new(1, 0, width, height)));
            var results = BmwSfrAnalyzer.Analyze(image, regions, new());
            Assert.Equal(regions.Select(r => r.Id), results.Select(r => r.Id));
            Assert.All(results.Take(257), result =>
            {
                Assert.Equal("target_not_found", result.Reason);
                Assert.Equal(4, result.Edges.Count);
            });
            Assert.Equal("invalid_search_roi", results[^1].Reason);
            regions.Add(regions[0]);
            Assert.Throws<ArgumentException>(() => BmwSfrAnalyzer.Analyze(image, regions, new()));
        }
        finally { pixels.Free(); }
    }

    [Fact]
    public void LargeManualBoxesKeepTheirOriginalPixelScaleAndMustFitTheSearch()
    {
        BmwSfrRoiSettings settings = new() { AlongEdgePixels = 9000, AcrossEdgePixels = 10000, CenterDistancePixels = 12000 };
        RoiRect automatic = new(20100, 19900, 200, 200);
        var box = settings.Resolve(BmwEdgeId.Right, automatic, 20000, 20000);
        Assert.Equal(new RoiRect(27500, 15000, 9000, 10000), box);
        Assert.True(BmwSfrRoiSettings.IsInside(box, new(0, 0, 36500, 25000)));
        Assert.False(BmwSfrRoiSettings.IsInside(box, new(0, 0, 36499, 25000)));
        settings.CenterDistancePixels = double.MaxValue;
        Assert.Equal(default(RoiRect), settings.Resolve(BmwEdgeId.Right, automatic, 20000, 20000));
        settings.CenterDistancePixels = double.PositiveInfinity;
        Assert.Throws<ArgumentException>(settings.Validate);
        settings.CenterDistancePixels = 0;
        settings.AlongEdgePixels = 39;
        Assert.Throws<ArgumentException>(settings.Validate);
    }
}
