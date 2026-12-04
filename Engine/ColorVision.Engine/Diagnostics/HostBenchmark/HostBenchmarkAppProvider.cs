using ColorVision.Common.ThirdPartyApps;
using System.Collections.Generic;
using System.Windows;

namespace ColorVision.Engine.Diagnostics.HostBenchmark;

public sealed class HostBenchmarkAppProvider : IThirdPartyAppProvider
{
    private static HostBenchmarkWindow? window;

    public IEnumerable<ThirdPartyAppInfo> GetThirdPartyApps()
    {
        yield return new ThirdPartyAppInfo
        {
            Name = EngineLocalization.Get("基准测试"),
            Group = "ColorVision",
            Category = ThirdPartyAppCategory.Internal,
            Order = 3,
            IconGlyph = ThirdPartyAppIconGlyphs.Statistics,
            LaunchAction = OpenWindow,
        };
    }

    private static void OpenWindow()
    {
        if (window is not null)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            return;
        }

        window = new HostBenchmarkWindow { Owner = Application.Current.MainWindow };
        window.Closed += (_, _) => window = null;
        window.Show();
    }
}
