using ColorVision.Recovery;
using ColorVision.UI.Shell;
using System.Diagnostics;

namespace ColorVision.UI.Tests;

public sealed class StartupMaintenanceLifecycleTests
{
    [Fact]
    public void SelectedPluginRestartUsesOneJsonArgumentAndRoundTripsExactKeys()
    {
        string[] keys = ["插件 A", "plugin-with-space and \"quote\"", "legacy\\name"];
        ProcessStartInfo start = StartupMaintenanceController.CreateRestartStartInfo(
            @"C:\Program Files\ColorVision\ColorVision.exe", 1234, StartupMaintenanceMode.SkipSelectedPlugins, keys);
        Assert.Equal("--startup-skip-plugins", start.ArgumentList[^2]);
        var parser = new ArgumentParser();
        parser.AddArgument(StartupMaintenanceController.ArgumentName);
        parser.AddArgument(StartupMaintenanceController.SkipPluginsArgumentName);
        var parsed = parser.ParseSnapshot(start.ArgumentList.Skip(3).ToArray());
        Assert.Equal("skip-plugins", parsed.Values[StartupMaintenanceController.ArgumentName]);
        Assert.Equal(keys, StartupMaintenanceController.ParseSkippedPluginKeys(parsed.Values[StartupMaintenanceController.SkipPluginsArgumentName]));
        Assert.Empty(parsed.PositionalArguments);
    }

    [Fact]
    public void SelectedPluginRestartWithoutASelectionCannotLaunch()
        => Assert.Throws<ArgumentException>(() => StartupMaintenanceController.CreateRestartStartInfo(
            @"C:\Program Files\ColorVision\ColorVision.exe", 1234, StartupMaintenanceMode.SkipSelectedPlugins));
}
