using System.Net.NetworkInformation;

namespace GlassBar.Widgets;

public enum NetworkKind
{
    Offline,
    Ethernet,
    Wifi
}

public readonly record struct NetworkSnapshot(NetworkKind Kind, string AdapterName, bool IsConnected);

/// <summary>
/// Lightweight native .NET / Windows network status provider (Ethernet / Wi-Fi / Offline).
/// </summary>
public sealed class NetworkStatusProvider
{
    public NetworkSnapshot Current { get; private set; } = new(NetworkKind.Offline, "Hors ligne", false);

    public NetworkSnapshot Sample()
    {
        try
        {
            var nics = NetworkInterface.GetAllNetworkInterfaces();
            NetworkSnapshot? wifiFallback = null;

            foreach (var nic in nics)
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                // Ignore common virtual adapters (WSL, Hyper-V, VPN loopback)
                string desc = nic.Description;
                if (desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("WSL", StringComparison.OrdinalIgnoreCase))
                    continue;

                var ipProps = nic.GetIPProperties();
                if (ipProps.GatewayAddresses.Count == 0)
                    continue;

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT)
                {
                    Current = new NetworkSnapshot(NetworkKind.Ethernet, nic.Name, true);
                    return Current;
                }

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    wifiFallback = new NetworkSnapshot(NetworkKind.Wifi, nic.Name, true);
                }
            }

            if (wifiFallback is not null)
            {
                Current = wifiFallback.Value;
                return Current;
            }
        }
        catch { }

        Current = new NetworkSnapshot(NetworkKind.Offline, "Hors ligne", false);
        return Current;
    }
}
