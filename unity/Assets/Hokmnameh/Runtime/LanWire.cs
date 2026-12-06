using System;
using System.Net;
using System.Net.Sockets;

namespace Hokmnameh.Unity
{
    [Serializable]
    public sealed class LanPacket
    {
        public string type = "";
        public int seat = -1;
        public int card = -1;
        public int suit = -1;
        public int cutIndex = -1;
        public int cutSeat = -1;
        public int round;
        public string commitment = "";
        public long version = -1;
        public string state = "";
        public string message = "";
    }

    internal static class LanWire
    {
        internal static bool IsLocalAddress(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = address.GetAddressBytes();
            return IPAddress.IsLoopback(address) || b[0] == 10 ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) ||
                (b[0] == 169 && b[1] == 254);
        }
    }
}
