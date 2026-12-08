using System;
using System.Net;
using System.Net.Sockets;
using Hokmnameh.Core;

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
        public int replacementMask;
        public string state = "";
        public string message = "";
    }

    internal static class LanWire
    {
        // Public envelope checks; never inspect another seat's cards or receive a seed.
        internal static bool IsCommitment(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char c in value) if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        internal static bool IsPrivateRoundView(GameSnapshot view, int seat)
        {
            if (view == null || seat < 0 || seat > 3 || view.yourSeat != seat || view.round < 1 ||
                view.ruleset != ClassicRules.ImmutableId || view.shuffleAlgorithmId != E04Shuffle.AlgorithmId ||
                view.dealPlanVersion != E04DealPlan.Version || !IsCommitment(view.shuffleCommitment) ||
                view.cutIndex < 1 || view.cutIndex > 51 || view.hand == null || view.handCounts == null ||
                view.handCounts.Length != 4 || view.hand.Length != view.handCounts[seat] ||
                view.hand.Length > ClassicRules.CardsPerSeat) return false;
            ulong seen = 0;
            foreach (int card in view.hand)
            {
                if (card < 0 || card > 51 || (seen & (1UL << card)) != 0) return false;
                seen |= 1UL << card;
            }
            foreach (int count in view.handCounts)
                if (count < 0 || count > ClassicRules.CardsPerSeat) return false;
            return true;
        }

        // An authenticated guest may send exactly one command, not an
        // authority envelope. Identity is bound by the pairing channel; any
        // claimed seat, state, replacement flags or mixed command is invalid.
        // These sentinel values match the existing HKM-LAN/2 client packets.
        internal static bool IsGuestCommand(LanPacket packet)
        {
            if (packet == null || packet.seat != -1 || packet.cutSeat != -1 ||
                packet.round != 0 || packet.replacementMask != 0 ||
                !string.IsNullOrEmpty(packet.state) ||
                !string.IsNullOrEmpty(packet.message) ||
                !string.IsNullOrEmpty(packet.commitment))
                return false;

            switch (packet.type)
            {
                case "ping":
                    return packet.version == -1 && packet.card == -1 &&
                        packet.suit == -1 && packet.cutIndex == -1;
                case "play":
                    return packet.version >= 0 && packet.card >= 0 && packet.card < 52 &&
                        packet.suit == -1 && packet.cutIndex == -1;
                case "trump":
                    return packet.version >= 0 && packet.suit >= 0 && packet.suit < 4 &&
                        packet.card == -1 && packet.cutIndex == -1;
                case "cut":
                    return packet.version >= 0 && packet.cutIndex >= 1 && packet.cutIndex <= 51 &&
                        packet.card == -1 && packet.suit == -1;
                default:
                    return false;
            }
        }

        internal static bool IsReplacementMask(int mask) => mask >= 0 && (mask & ~14) == 0;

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
