using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace DropLane;

public static class Net
{
    private const string RuleName = "DropLane";
    private static readonly string[] VirtualHints = ["virtual", "vmware", "hyper-v", "vpn", "tap-", "tunnel", "wsl", "docker", "loopback"];

    /// <summary>The address other devices can reach: a real adapter that has a router behind it.</summary>
    public static string? LanAddress() =>
        (from nic in NetworkInterface.GetAllNetworkInterfaces()
         where nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
         let props = nic.GetIPProperties()
         where props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any))
         let ip = props.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
         where ip != null
         let isVirtual = VirtualHints.Any(h => nic.Description.Contains(h, StringComparison.OrdinalIgnoreCase))
         let isWifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
         orderby isVirtual, !isWifi
         select ip.Address.ToString()).FirstOrDefault();

    /// <summary>True when our rule exists for this exact program and port. Moving the program needs a new rule.</summary>
    /// <remarks>Read from the registry because netsh's text loses letters outside the PC's own code page.</remarks>
    public static bool FirewallAllows(string exe, int port)
    {
        using var rules = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules");
        return rules != null && rules.GetValueNames().Any(n => rules.GetValue(n) is string rule && RuleAllows(rule, exe, port));
    }

    private static bool RuleAllows(string rule, string exe, int port)
    {
        var parts = rule.Split('|');
        bool Has(string part) => parts.Contains(part, StringComparer.OrdinalIgnoreCase);
        return Has("Name=" + RuleName) && Has("Action=Allow") && Has("Active=TRUE") && Has("Dir=In") && Has("LPort=" + port) && Has("App=" + exe);
    }

    /// <summary>Runs in the elevated copy of the app: local network only, one program, one port.</summary>
    public static async Task<int> AddFirewallRule(string exe, int port)
    {
        await Netsh("advfirewall", "firewall", "delete", "rule", $"name={RuleName}");
        // A dismissed Windows prompt leaves block rules for this program, and those would win.
        await Netsh("advfirewall", "firewall", "delete", "rule", "name=all", "dir=in", $"program={exe}");
        return await Netsh("advfirewall", "firewall", "add", "rule", $"name={RuleName}", "dir=in", "action=allow",
            $"program={exe}", "protocol=TCP", $"localport={port}", "remoteip=localsubnet", "profile=any");
    }

    private static async Task<int> Netsh(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args) { CreateNoWindow = true, UseShellExecute = false };
        using var p = Process.Start(info)!;
        await p.WaitForExitAsync();
        return p.ExitCode;
    }
}
