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
            // The LAN client consumes the same shared-core 5+4+4 snapshots as
            // the online room. Intermediate packet states are never sent by the
            // LAN host; a wrong phase/cursor must fail before UI or input uses it.
            bool choosing = view.phase == (int)GamePhase.ChoosingTrump;
            bool dealt = view.phase == (int)GamePhase.Playing ||
                view.phase == (int)GamePhase.Waiting || view.phase == (int)GamePhase.Finished;
            if ((!choosing && !dealt) || view.hakem < 0 || view.hakem > 3 ||
                view.turn < 0 || view.turn > 3 || view.trump < (choosing ? -1 : 0) ||
                view.trump > (choosing ? -1 : 3) ||
                view.dealCursor != E04DealPlan.Cursor(choosing ? 0 : 2) ||
                view.tricksWon == null || view.tricksWon.Length != 2 ||
                view.matchPoints == null || view.matchPoints.Length != 2 ||
                view.observedVoidSuits == null || view.observedVoidSuits.Length != 4 ||
                view.trick == null || view.lastTrick == null ||
                view.trick.Length > 3 || (view.lastTrick.Length != 0 && view.lastTrick.Length != 4) ||
                view.ledSuit < -1 || view.ledSuit > 3) return false;
            int completed = view.tricksWon[0] + view.tricksWon[1];
            if (view.tricksWon[0] < 0 || view.tricksWon[0] > 13 ||
                view.tricksWon[1] < 0 || view.tricksWon[1] > 13 || completed > 13 ||
                view.matchPoints[0] < 0 || view.matchPoints[1] < 0 ||
                (choosing && (completed != 0 || view.trick.Length != 0 || view.turn != view.hakem)) ||
                ((completed == 0) != (view.lastTrick.Length == 0)) ||
                ((choosing || view.phase == (int)GamePhase.Playing) &&
                    (view.tricksWon[0] >= ClassicRules.TricksToWinRound || view.tricksWon[1] >= ClassicRules.TricksToWinRound)) ||
                ((view.phase == (int)GamePhase.Waiting || view.phase == (int)GamePhase.Finished) &&
                    (Math.Max(view.tricksWon[0],view.tricksWon[1]) != ClassicRules.TricksToWinRound ||
                        Math.Min(view.tricksWon[0],view.tricksWon[1]) >= ClassicRules.TricksToWinRound)) ||
                (view.phase != (int)GamePhase.Playing && view.trick.Length != 0) ||
                (view.lastTrick.Length == 0 ? view.lastTrickWinner != -1 :
                    view.lastTrickWinner < 0 || view.lastTrickWinner > 3) ||
                (view.phase == (int)GamePhase.Finished ? view.winnerTeam < 0 || view.winnerTeam > 1 :
                    view.winnerTeam != -1)) return false;
            ulong seen = 0;
            foreach (int card in view.hand)
            {
                if (card < 0 || card > 51 || (seen & (1UL << card)) != 0) return false;
                seen |= 1UL << card;
            }
            int remaining = 0;
            foreach (int mask in view.observedVoidSuits)
                if (mask < 0 || mask > 0x0f) return false;
            foreach (int count in view.handCounts)
            {
                if (count < 0 || count > ClassicRules.CardsPerSeat ||
                    (choosing && count != ClassicRules.PreliminaryCardsPerSeat)) return false;
                remaining += count;
            }
            foreach (int card in view.hand)
                if ((view.observedVoidSuits[seat] & (1 << HokmGame.SuitOf(card))) != 0) return false;
            // Validate public ordered card history and exact seat-level card counts.
            // A correct total count alone cannot establish which seats have played.
            int seats = 0, offset = 0;
            int leadSeat = completed == 0 ? view.hakem : view.lastTrickWinner;
            foreach (var played in view.trick)
            {
                if (played == null || played.seat < 0 || played.seat > 3 ||
                    played.card < 0 || played.card > 51 || played.seat != (leadSeat + offset++) % 4 ||
                    (seats & (1 << played.seat)) != 0 || (seen & (1UL << played.card)) != 0)
                    return false;
                if (view.trick[0] != played && HokmGame.SuitOf(played.card) != HokmGame.SuitOf(view.trick[0].card) &&
                    (view.observedVoidSuits[played.seat] & (1 << HokmGame.SuitOf(view.trick[0].card))) == 0) return false;
                seats |= 1 << played.seat;
                seen |= 1UL << played.card;
            }
            if (view.ledSuit != (view.trick.Length == 0 ? -1 : HokmGame.SuitOf(view.trick[0].card)) ||
                remaining != view.dealCursor - 4 * completed - view.trick.Length) return false;
            if (view.phase == (int)GamePhase.Playing && view.turn != (leadSeat + view.trick.Length) % 4) return false;
            for (int i = 0; i < 4; ++i)
            {
                int expected = choosing ? ClassicRules.PreliminaryCardsPerSeat :
                    ClassicRules.CardsPerSeat - completed - ((seats & (1 << i)) == 0 ? 0 : 1);
                if (view.handCounts[i] != expected) return false;
            }
            seats = 0; offset = 0;
            foreach (var played in view.lastTrick)
            {
                if (played == null || played.seat < 0 || played.seat > 3 ||
                    played.card < 0 || played.card > 51 ||
                    played.seat != (view.lastTrick[0].seat + offset++) % 4 ||
                    (seats & (1 << played.seat)) != 0 || (seen & (1UL << played.card)) != 0) return false;
                if (HokmGame.SuitOf(played.card) != HokmGame.SuitOf(view.lastTrick[0].card) &&
                    (view.observedVoidSuits[played.seat] & (1 << HokmGame.SuitOf(view.lastTrick[0].card))) == 0) return false;
                seats |= 1 << played.seat;
                seen |= 1UL << played.card;
            }
            if (completed > 0 && (HokmGame.DetermineTrickWinner(view.lastTrick,view.trump) != view.lastTrickWinner ||
                view.tricksWon[HokmGame.TeamOf(view.lastTrickWinner)] == 0)) return false;
            return true;
        }

        // An authenticated guest may send exactly one command, not an
        // authority envelope. Identity is bound by the pairing channel; any
        // claimed seat, state, replacement flags or mixed command is invalid.
        // These sentinel values match the HKM-LAN/3 client packets.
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

        // An authenticated MAC does not validate the authority message shape.
        // A heartbeat must attest the exact observed seat, state version and
        // replacement mask. An error is a notice, not freshness evidence.
        internal static bool IsAuthorityPacket(LanPacket packet,int seat,long currentVersion,int currentMask)
        {
            if(packet==null||packet.seat<1||packet.seat>3||packet.version<0||
                packet.card!=-1||packet.suit!=-1||packet.cutIndex!=-1||
                !IsReplacementMask(packet.replacementMask)||(packet.replacementMask&(1<<packet.seat))!=0||
                packet.message==null||packet.message.Length>160||packet.state==null||packet.commitment==null)return false;
            bool noCut=packet.cutSeat==-1&&packet.round==0&&packet.commitment.Length==0;
            if(packet.type=="welcome")return seat==-1&&noCut&&packet.state.Length==0;
            if(seat<1||seat>3||packet.seat!=seat||packet.version<currentVersion)return false;
            switch(packet.type)
            {
                case "heartbeat":
                    return noCut&&packet.state.Length==0&&packet.version==currentVersion&&packet.replacementMask==currentMask;
                case "error":
                    return noCut&&packet.state.Length==0&&packet.message.Length>0;
                case "cut-state":
                    return packet.cutSeat>=0&&packet.cutSeat<=3&&packet.round>=1&&IsCommitment(packet.commitment)&&
                        packet.state.Length==0&&packet.message.Length==0;
                case "state":
                    return noCut&&packet.state.Length>0&&packet.message.Length==0;
                default:return false;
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
