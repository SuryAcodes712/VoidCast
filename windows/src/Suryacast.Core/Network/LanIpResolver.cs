using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Suryacast.Core.Network
{
    public sealed record NicCandidate(
        string Name,
        NetworkInterfaceType InterfaceType,
        string IpAddress,
        string Description = "");

    /// <summary>
    /// Resolves and ranks real local LAN IPv4 addresses while filtering out virtual, VPN, and tunnel adapters.
    /// </summary>
    public static class LanIpResolver
    {
        private static readonly Regex VirtualAdapterRegex = new(
            "virtualbox|vbox|vmware|vmnet|hyper-v|vethernet|wsl|docker|nordlynx|tailscale|wireguard",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsVirtualOrExcludedAdapter(string? name, string? description = null)
        {
            if (!string.IsNullOrWhiteSpace(name) && VirtualAdapterRegex.IsMatch(name))
                return true;

            if (!string.IsNullOrWhiteSpace(description) && VirtualAdapterRegex.IsMatch(description))
                return true;

            return false;
        }

        public static IReadOnlyList<NicCandidate> GetLocalLanIpAddresses()
        {
            var results = new List<NicCandidate>();

            try
            {
                foreach (NetworkInterface netInterface in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (netInterface.OperationalStatus != OperationalStatus.Up)
                        continue;

                    if (netInterface.NetworkInterfaceType is NetworkInterfaceType.Loopback
                        or NetworkInterfaceType.Tunnel
                        or NetworkInterfaceType.Ppp)
                    {
                        continue;
                    }

                    if (IsVirtualOrExcludedAdapter(netInterface.Name, netInterface.Description))
                        continue;

                    IPInterfaceProperties ipProps = netInterface.GetIPProperties();
                    foreach (UnicastIPAddressInformation addr in ipProps.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork ||
                            IPAddress.IsLoopback(addr.Address) ||
                            IsLinkLocalIpv4(addr.Address))
                        {
                            continue;
                        }

                        results.Add(new NicCandidate(
                            netInterface.Name,
                            netInterface.NetworkInterfaceType,
                            addr.Address.ToString(),
                            netInterface.Description));
                    }
                }
            }
            catch
            {
                // Ignore NIC enumeration errors and fall back to already collected candidates
            }

            return results;
        }

        public static string GetBestLanIpAddress()
        {
            return SelectBestLanIp(GetLocalLanIpAddresses());
        }

        public static string SelectBestLanIp(IEnumerable<NicCandidate>? candidates)
        {
            if (candidates == null)
                return "127.0.0.1";

            string? bestIp = null;
            int bestScore = int.MinValue;

            foreach (NicCandidate candidate in candidates)
            {
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.IpAddress))
                    continue;

                if (candidate.InterfaceType is NetworkInterfaceType.Loopback
                    or NetworkInterfaceType.Tunnel
                    or NetworkInterfaceType.Ppp)
                {
                    continue;
                }

                if (IsVirtualOrExcludedAdapter(candidate.Name, candidate.Description))
                    continue;

                if (!IPAddress.TryParse(candidate.IpAddress, out IPAddress? ip) ||
                    ip.AddressFamily != AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(ip) ||
                    IsLinkLocalIpv4(ip))
                {
                    continue;
                }

                int score = ScoreCandidate(candidate.InterfaceType, ip);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIp = ip.ToString();
                }
            }

            return bestIp ?? "127.0.0.1";
        }

        private static int ScoreCandidate(NetworkInterfaceType interfaceType, IPAddress ip)
        {
            int interfaceScore = interfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => 200,
                NetworkInterfaceType.Ethernet => 200,
                NetworkInterfaceType.GigabitEthernet => 200,
                _ => 100
            };

            byte[] bytes = ip.GetAddressBytes();
            int subnetScore = 0;
            if (bytes[0] == 192 && bytes[1] == 168)
            {
                subnetScore = 30;
            }
            else if (bytes[0] == 10)
            {
                subnetScore = 20;
            }
            else if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
            {
                subnetScore = 10;
            }

            return interfaceScore + subnetScore;
        }

        private static bool IsLinkLocalIpv4(IPAddress ip)
        {
            byte[] bytes = ip.GetAddressBytes();
            return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
        }
    }
}
