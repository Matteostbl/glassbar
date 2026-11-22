using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace GlassBar.Widgets;

public enum NetworkKind
{
    Offline,
    Ethernet,
    Wifi
}

public readonly record struct NetworkSnapshot(NetworkKind Kind, string AdapterName, bool IsConnected);

public sealed record WifiNetworkEntry(string Ssid, int SignalPercent, bool IsConnected, bool IsSecured);

public sealed record NetworkDetailedStatus(
    NetworkKind Kind,
    string DisplayName,
    string AdapterDescription,
    string SpeedOrSignalLabel,
    int StrengthPercent,
    string LocalIp,
    bool IsConnected,
    bool HasWifiAdapter);

/// <summary>
/// Lightweight native .NET / Windows network status provider (Ethernet / Wi-Fi / Offline)
/// with on-demand IP, link speed, Wi-Fi SSID, nearby Wi-Fi network list, and profile connect.
/// </summary>
public sealed class NetworkStatusProvider
{
    public NetworkSnapshot Current { get; private set; } = new(NetworkKind.Offline, "Hors ligne", false);

    public NetworkSnapshot Sample()
    {
        try
        {
            var (activeNic, kind, _) = FindActiveAdapter();
            if (activeNic is not null)
            {
                Current = new NetworkSnapshot(kind, activeNic.Name, true);
                return Current;
            }
        }
        catch { }

        Current = new NetworkSnapshot(NetworkKind.Offline, "Hors ligne", false);
        return Current;
    }

    public NetworkDetailedStatus GetDetailedStatus()
    {
        try
        {
            var (activeNic, kind, hasWifi) = FindActiveAdapter();
            if (activeNic is null)
            {
                return new NetworkDetailedStatus(
                    NetworkKind.Offline,
                    "Hors ligne",
                    "Aucune connexion active",
                    "Déconnecté",
                    0,
                    "—",
                    false,
                    hasWifi);
            }

            string ip = GetIpv4Address(activeNic) ?? "—";
            long speedBps = activeNic.Speed;
            string speedLabel = FormatSpeed(speedBps);

            if (kind == NetworkKind.Wifi)
            {
                var (ssid, signal) = QueryCurrentWifiInfo();
                string name = !string.IsNullOrWhiteSpace(ssid) ? ssid : activeNic.Name;
                int pct = signal >= 0 ? signal : 80;
                return new NetworkDetailedStatus(
                    NetworkKind.Wifi,
                    name,
                    activeNic.Description,
                    $"{pct}%",
                    pct,
                    ip,
                    true,
                    true);
            }

            return new NetworkDetailedStatus(
                NetworkKind.Ethernet,
                string.IsNullOrWhiteSpace(activeNic.Name) ? "Ethernet" : activeNic.Name,
                activeNic.Description,
                speedLabel,
                100,
                ip,
                true,
                hasWifi);
        }
        catch
        {
            return new NetworkDetailedStatus(NetworkKind.Offline, "Hors ligne", "", "Déconnecté", 0, "—", false, false);
        }
    }

    public List<WifiNetworkEntry> ScanWifiNetworks()
    {
        var results = new List<WifiNetworkEntry>();
        try
        {
            var (connectedSsid, _) = QueryCurrentWifiInfo();
            string output = RunNetsh("wlan show networks mode=bssid");
            if (string.IsNullOrWhiteSpace(output)) return results;

            string? curSsid = null;
            int curSignal = 0;
            bool curSecured = true;

            void Flush()
            {
                if (!string.IsNullOrWhiteSpace(curSsid) &&
                    !results.Any(r => r.Ssid.Equals(curSsid, StringComparison.OrdinalIgnoreCase)))
                {
                    bool isConn = !string.IsNullOrWhiteSpace(connectedSsid) &&
                                  curSsid.Equals(connectedSsid, StringComparison.OrdinalIgnoreCase);
                    results.Add(new WifiNetworkEntry(curSsid, curSignal > 0 ? curSignal : 60, isConn, curSecured));
                }
            }

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;

                string key = line[..colon].Trim();
                string val = line[(colon + 1)..].Trim();

                if (key.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) &&
                    !key.StartsWith("BSSID", StringComparison.OrdinalIgnoreCase))
                {
                    Flush();
                    curSsid = val;
                    curSignal = 0;
                    curSecured = true;
                }
                else if (key.Contains("Authentification", StringComparison.OrdinalIgnoreCase) ||
                         key.Contains("Authentication", StringComparison.OrdinalIgnoreCase))
                {
                    curSecured = !val.Contains("Open", StringComparison.OrdinalIgnoreCase) &&
                                 !val.Contains("Ouvert", StringComparison.OrdinalIgnoreCase);
                }
                else if (key.Contains("Signal", StringComparison.OrdinalIgnoreCase))
                {
                    string digits = new string(val.Where(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out int sig) && sig > curSignal)
                        curSignal = Math.Clamp(sig, 0, 100);
                }
            }

            Flush();
        }
        catch { }

        return results
            .OrderByDescending(n => n.IsConnected)
            .ThenByDescending(n => n.SignalPercent)
            .ToList();
    }

    public bool TryConnectWifiProfile(string ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return false;
        try
        {
            string safe = ssid.Replace("\"", "");
            string res = RunNetsh($"wlan connect name=\"{safe}\"");
            return !string.IsNullOrWhiteSpace(res) &&
                   !res.Contains("introuvable", StringComparison.OrdinalIgnoreCase) &&
                   !res.Contains("not found", StringComparison.OrdinalIgnoreCase) &&
                   !res.Contains("erreur", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static (string? ssid, int signal) QueryCurrentWifiInfo()
    {
        string output = RunNetsh("wlan show interfaces");
        if (string.IsNullOrWhiteSpace(output)) return (null, -1);

        string? ssid = null;
        int signal = -1;
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();

            if (key.Equals("SSID", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                ssid = val;
            else if (key.Contains("Signal", StringComparison.OrdinalIgnoreCase))
            {
                string digits = new string(val.Where(char.IsDigit).ToArray());
                if (int.TryParse(digits, out int sig))
                    signal = Math.Clamp(sig, 0, 100);
            }
        }
        return (ssid, signal);
    }

    private static string RunNetsh(string args)
    {
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "netsh.exe",
                    Arguments = args,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                }
            };
            p.Start();
            string txt = p.StandardOutput.ReadToEnd();
            p.WaitForExit(1800);
            return txt;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static (NetworkInterface? active, NetworkKind kind, bool hasWifi) FindActiveAdapter()
    {
        var nics = NetworkInterface.GetAllNetworkInterfaces();
        NetworkInterface? wifiUp = null;
        bool hasWifi = false;

        foreach (var nic in nics)
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                hasWifi = true;

            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            string desc = nic.Description;
            if (desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("WSL", StringComparison.OrdinalIgnoreCase))
                continue;

            var ipProps = nic.GetIPProperties();
            if (ipProps.GatewayAddresses.Count == 0)
                continue;

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT)
                return (nic, NetworkKind.Ethernet, hasWifi);

            if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                wifiUp = nic;
        }

        if (wifiUp is not null)
            return (wifiUp, NetworkKind.Wifi, true);

        return (null, NetworkKind.Offline, hasWifi);
    }

    private static string? GetIpv4Address(NetworkInterface nic)
    {
        try
        {
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                    return addr.Address.ToString();
            }
        }
        catch { }
        return null;
    }

    private static string FormatSpeed(long bps)
    {
        if (bps <= 0) return "Connecté";
        double gbps = bps / 1_000_000_000.0;
        if (gbps >= 1.0) return $"{gbps:0.#} Gbit/s";
        double mbps = bps / 1_000_000.0;
        return $"{mbps:0} Mbit/s";
    }
}
