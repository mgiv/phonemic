using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Phonemic.Server;

/// <summary>The IPv4 addresses a phone on the same Wi-Fi can reach this PC on.</summary>
public static class LanAddresses
{
    public static string[] All()
    {
        var found = new List<string>();

        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect("8.8.8.8", 80);
            if (probe.LocalEndPoint is IPEndPoint endpoint)
                Add(found, endpoint.Address.ToString());
        }
        catch
        {
            // No route out; the interface scan below still finds LAN addresses.
        }

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    Add(found, unicast.Address.ToString());
                }
            }
        }
        catch
        {
            // Best effort only.
        }

        return found.Count > 0 ? found.ToArray() : new[] { "127.0.0.1" };
    }

    private static void Add(List<string> list, string ip)
    {
        if (!list.Contains(ip))
            list.Add(ip);
    }
}
