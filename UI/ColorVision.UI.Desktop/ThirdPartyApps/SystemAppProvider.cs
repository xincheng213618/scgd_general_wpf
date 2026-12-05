using ColorVision.Common.ThirdPartyApps;

namespace ColorVision.UI.Desktop.ThirdPartyApps
{
    public class SystemAppProvider : IThirdPartyAppProvider
    {
        public IEnumerable<ThirdPartyAppInfo> GetThirdPartyApps()
        {
            yield return new ThirdPartyAppInfo
            {
                Name = "Network Connections",
                Group = Properties.Resources.SystemTools,
                Category = ThirdPartyAppCategory.System,
                LaunchPath = "control.exe",
                LaunchArguments = "ncpa.cpl",
            };
        }
    }
}
