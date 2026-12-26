using ColorVision.Engine.Services.Devices.Algorithm;

namespace ColorVision.UI.Tests;

public sealed class LocalAlgorithmResultDirectoryTests
{
    [Fact]
    public void OverrideDoesNotRequireServiceAndDefaultWinsAmongServices()
    {
        Assert.Equal(@"C:\Results", LocalAlgorithmResultDirectory.Resolve(@"C:\Results", [], DateTime.Today));
        var first = new ConfigAlgorithm { Code = "DEV.Algorithm.Other" };
        var preferred = new ConfigAlgorithm { Code = "DEV.Algorithm.Default" };
        preferred.FileServerCfg.DataBasePath = @"E:\Chosen";
        Assert.Equal(@"E:\Chosen\DEV.Algorithm.Default\Data\2026-09-18", LocalAlgorithmResultDirectory.Resolve("", [first, preferred], new(2026,9,18)));
        Assert.Throws<InvalidOperationException>(() => LocalAlgorithmResultDirectory.Resolve("", [], DateTime.Today));
        Assert.Throws<InvalidOperationException>(() => LocalAlgorithmResultDirectory.Resolve("", [first, new ConfigAlgorithm { Code = "Second" }], DateTime.Today));
    }
}
