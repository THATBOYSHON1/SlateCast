using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SlateCast.Host.Wpf.Services;

public sealed record NetworkAdapterInfo(
    string Name,
    string Description,
    string IpAddress,
    bool IsVirtualOrVpn,
    bool HasGateway)
{
    public string DisplayLabel => $"{Name} — {IpAddress}" + (IsVirtualOrVpn ? " (VPN/Virtual)" : "");
    public override string ToString() => DisplayLabel;
}

/// <summary>
/// Auto-detects active physical Wi-Fi/Ethernet LAN IPv4 addresses while filtering out
/// loopback, APIPA, WSL, Hyper-V, Docker, and WireGuard/VPN virtual adapters.
/// </summary>
public static class NetworkAdapterService
{
    private static readonly string[] VirtualTokens =
    [
        "wireguard", "wintun", "vpn", "tunnel", "virtual", "hyper-v",
        "vethernet", "wsl", "docker", "vmware", "virtualbox", "tailscale", "zerotier"
    ];

    public static IReadOnlyList<NetworkAdapterInfo> GetLanAdapters()
    {
        var results = new List<NetworkAdapterInfo>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback) continue;

            var ipProps = nic.GetIPProperties();
            var hasGateway = ipProps.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(g.Address) &&
                !g.Address.Equals(IPAddress.Any));

            var text = $"{nic.Name} {nic.Description}".ToLowerInvariant();
            var isVirtual = VirtualTokens.Any(text.Contains) ||
                            nic.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Unknown;

            foreach (var unicast in ipProps.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = unicast.Address.ToString();
                if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;

                // Filter out common WireGuard tunnel subnet 10.8.0.x unless explicitly selected
                if (ip.StartsWith("10.8.0.")) isVirtual = true;

                results.Add(new NetworkAdapterInfo(nic.Name, nic.Description, ip, isVirtual, hasGateway));
            }
        }

        // Physical adapters with a gateway first, then physical without gateway, then virtual/VPN
        return results
            .OrderBy(a => a.IsVirtualOrVpn ? 1 : 0)
            .ThenByDescending(a => a.HasGateway)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static NetworkAdapterInfo? PickPreferredAdapter(string? preferredName = null)
    {
        var list = GetLanAdapters();
        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            var match = list.FirstOrDefault(a => string.Equals(a.Name, preferredName, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return list.FirstOrDefault(a => !a.IsVirtualOrVpn) ?? list.FirstOrDefault();
    }

    public static string CheckFirewallRuleStatus(int port)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name=\"SlateCast LAN TCP {port}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return "UNKNOWN";
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            if (output.Contains("Rule Name:", StringComparison.OrdinalIgnoreCase) &&
                output.Contains("Allow", StringComparison.OrdinalIgnoreCase))
            {
                return $"OPEN (TCP/UDP {port})";
            }
            return $"CLOSED (Run Enable-LanFirewall.ps1)";
        }
        catch
        {
            return "UNKNOWN";
        }
    }
}
