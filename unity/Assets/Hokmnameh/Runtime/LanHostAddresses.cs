using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;

namespace Hokmnameh.Unity
{
    // Presentation-only phone address inventory. No DNS, external services,
    // probing, credential sharing, or changes to the authenticated LAN channel.
    internal static class LanHostAddresses
    {
        private const int MaxCandidates = 8;

        internal static string[] Read()
        {
            var found = new Dictionary<string, int>(StringComparer.Ordinal);
            NetworkInterface[] networks;
            try { networks = NetworkInterface.GetAllNetworkInterfaces(); }
            catch (Exception) { return Array.Empty<string>(); } // optional on some Android runtimes

            foreach (var network in networks)
            {
                try
                {
                    // Some handset hotspot interfaces report Unknown even while usable.
                    if (network.OperationalStatus != OperationalStatus.Up &&
                        network.OperationalStatus != OperationalStatus.Unknown) continue;
                    var kind = network.NetworkInterfaceType;
                    if (kind == NetworkInterfaceType.Loopback || kind == NetworkInterfaceType.Tunnel) continue;
                    foreach (var entry in network.GetIPProperties().UnicastAddresses)
                    {
                        IPAddress address = entry.Address;
                        if (!LanWire.IsLocalAddress(address) || IPAddress.IsLoopback(address)) continue;

                        byte[] bytes = address.GetAddressBytes();
                        bool linkLocal = bytes[0] == 169 && bytes[1] == 254;
                        int rank = (linkLocal ? 100 : 0) + (kind == NetworkInterfaceType.Wireless80211 ? 0 :
                            kind == NetworkInterfaceType.Ethernet ? 1 : 2);
                        string text = address.ToString();
                        if (!found.TryGetValue(text, out int prior) || rank < prior)
                            found[text] = rank;
                    }
                }
                catch (Exception) { /* an interface may disappear during enumeration */ }
            }

            var ordered = new List<KeyValuePair<string, int>>(found);
            ordered.Sort((a, b) =>
            {
                int byRank = a.Value.CompareTo(b.Value);
                return byRank != 0 ? byRank : string.CompareOrdinal(a.Key, b.Key);
            });
            var result = new string[Math.Min(MaxCandidates, ordered.Count)];
            for (int i = 0; i < result.Length; i++) result[i] = ordered[i].Key;
            return result;
        }
    }
}
