using ColorVision.ToolPlugins.ThirdPartyApps;
using System.Globalization;

namespace ColorVision.UI.Tests
{
    public class NetworkAdapterPriorityServiceTests
    {
        [Theory]
        [InlineData("zh-CN", "上网网卡选择")]
        [InlineData("en-US", "Choose Internet Adapter")]
        [InlineData("zh-TW", "選擇上網網路介面卡")]
        public void InternalAppProvider_RegistersNetworkAdapterPriorityTool(string culture, string expectedName)
        {
            CultureInfo previousCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                var app = Assert.Single(new InternalAppProvider().GetThirdPartyApps());

                Assert.Equal(expectedName, app.Name);
                Assert.Equal("tools.network-adapter.open", app.ActionId);
                Assert.NotNull(app.LaunchAction);
            }
            finally
            {
                CultureInfo.CurrentUICulture = previousCulture;
            }
        }

        [Fact]
        public void ParseAdapters_PreservesChineseAliasAndSortsPreferredRouteFirst()
        {
            const string json = """
                [
                  {
                    "InterfaceIndex": 18,
                    "InterfaceAlias": "以太网 2",
                    "ConnectionState": "Disconnected",
                    "InterfaceMetric": 25,
                    "AutomaticMetric": "Enabled",
                    "IPv4Address": "10.0.0.2",
                    "DefaultGateway": "",
                    "RouteMetric": null
                  },
                  {
                    "InterfaceIndex": 7,
                    "InterfaceAlias": "以太网",
                    "ConnectionState": "Connected",
                    "InterfaceMetric": 5,
                    "AutomaticMetric": "Disabled",
                    "IPv4Address": "192.168.1.20",
                    "DefaultGateway": "192.168.1.1",
                    "DnsServers": "114.114.114.114",
                    "RouteMetric": 0
                  }
                ]
                """;

            var adapters = NetworkAdapterPriorityService.ParseAdapters(json);

            Assert.Equal(2, adapters.Count);
            Assert.Equal("以太网", adapters[0].InterfaceAlias);
            Assert.Equal("5", adapters[0].EffectiveMetricText);
            Assert.Equal("114.114.114.114", adapters[0].DnsServers);
            Assert.Equal("以太网 2", adapters[1].InterfaceAlias);
        }

        [Fact]
        public void BuildSetPreferredScript_UsesInterfaceIndexAndConfirmedMetric()
        {
            string script = NetworkAdapterPriorityService.BuildSetPreferredScript(12);

            Assert.Contains("-InterfaceIndex 12", script, StringComparison.Ordinal);
            Assert.Contains("-AutomaticMetric Disabled", script, StringComparison.Ordinal);
            Assert.Contains("-InterfaceMetric 5", script, StringComparison.Ordinal);
            Assert.DoesNotContain("InterfaceAlias", script, StringComparison.Ordinal);
        }

        [Fact]
        public void BuildRestoreAutomaticMetricScript_EnablesAutomaticMetric()
        {
            string script = NetworkAdapterPriorityService.BuildRestoreAutomaticMetricScript(12);

            Assert.Contains("-InterfaceIndex 12", script, StringComparison.Ordinal);
            Assert.Contains("-AutomaticMetric Enabled", script, StringComparison.Ordinal);
            Assert.DoesNotContain("-InterfaceMetric", script, StringComparison.Ordinal);
        }

        [Fact]
        public void BuildSetDnsAndFlushScript_TargetsSelectedAdapterAndFlushesCache()
        {
            string script = NetworkAdapterPriorityService.BuildSetDnsAndFlushScript(12);

            Assert.Contains("Set-DnsClientServerAddress", script, StringComparison.Ordinal);
            Assert.Contains("-InterfaceIndex 12", script, StringComparison.Ordinal);
            Assert.Contains("-ServerAddresses '114.114.114.114'", script, StringComparison.Ordinal);
            Assert.Contains("Clear-DnsClientCache", script, StringComparison.Ordinal);
            Assert.True(
                script.IndexOf("Set-DnsClientServerAddress", StringComparison.Ordinal) <
                script.IndexOf("Clear-DnsClientCache", StringComparison.Ordinal));
            Assert.DoesNotContain("InterfaceAlias", script, StringComparison.Ordinal);
        }

        [Fact]
        public void BuildSetPreferredScript_RejectsInvalidInterfaceIndex()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => NetworkAdapterPriorityService.BuildSetPreferredScript(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => NetworkAdapterPriorityService.BuildSetDnsAndFlushScript(0));
        }
    }
}
