using cvColorVision;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Zeroconf;

namespace ColorVision.Engine.Services.Devices.SMU;

internal sealed record DiscoveredSmu(string Model, string IpAddress, string SerialNumber, Pss_Type Driver);

internal static class SmuDeviceDiscovery
{
    private static readonly string[] Services = ["_lxi._tcp.local.", "_scpi-raw._tcp.local."];

    internal static async Task<IReadOnlyList<DiscoveredSmu>> DiscoverAsync(CancellationToken token)
    {
        // Use DNS-SD identity records only. Opening a measurement session would initialize the instrument.
        var hosts = await ZeroconfResolver.ResolveAsync(Services, TimeSpan.FromSeconds(3), cancellationToken: token).ConfigureAwait(false);
        return GetDevices(hosts);
    }

    internal static IReadOnlyList<DiscoveredSmu> GetDevices(IEnumerable<IZeroconfHost> hosts)
    {
        var results = new List<DiscoveredSmu>();
        foreach (var host in hosts)
        {
            var services = host.Services.Values.Where(service => service.Ttl > 0 && Services.Contains(service.Name, StringComparer.OrdinalIgnoreCase));
            foreach (var properties in services.SelectMany(service => service.Properties))
            {
                string Field(string key) => properties.FirstOrDefault(p => key.Equals(p.Key, StringComparison.OrdinalIgnoreCase)).Value?.Trim() ?? string.Empty;
                if (!Field("Manufacturer").StartsWith("Keithley", StringComparison.OrdinalIgnoreCase)) continue;
                string model = Field("Model").ToUpperInvariant();
                if (model.StartsWith("MODEL ", StringComparison.Ordinal)) model = model[6..].TrimStart();
                if (DriverFor(model) is not { } driver) continue;
                string serial = Field("SerialNumber");
                foreach (string address in host.IPAddresses)
                {
                    if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork
                        || ip.GetAddressBytes()[0] is 0 or 127 or >= 224) continue;
                    results.Add(new(model, ip.ToString(), serial, driver));
                }
            }
        }

        // The same instrument can advertise both LXI and SCPI. Prefer the record with a serial number.
        return results.OrderByDescending(item => item.SerialNumber.Length > 0)
            .DistinctBy(item => item.IpAddress).OrderBy(item => item.Model, StringComparer.Ordinal)
            .ThenBy(item => item.IpAddress, StringComparer.Ordinal).ToArray();
    }

    private static Pss_Type? DriverFor(string model) => model switch
    {
        "2450" => Pss_Type.Keithley_2400,
        "2601A" or "2602A" or "2611A" or "2612A" or "2635A" or "2636A" or "2651A" or "2657A"
            or "2601B" or "2602B" or "2604B" or "2611B" or "2612B" or "2614B" or "2634B" or "2635B" or "2636B"
            => Pss_Type.Keithley_2600,
        _ => null
    };
}
