using System;

namespace Hokmnameh.Core
{
    // Deterministic, bounded local policies. ISMCTS is a separate milestone.
    public static class HokmBot
    {
        public const int Beginner = 0;
        public const int Intermediate = 1;
        public const int Hard = 2;

        public static int PickTrump(HokmGame game, int seat) => PickTrump(game.Snapshot(seat));
        public static int PickTrump(GameSnapshot view)
        {
            var cards = view.hand;
            var power = new int[4];
            // DEC-2026-0006: maximum suit count in the initial five; ties use suit order 0..3.
            foreach (int card in cards) power[HokmGame.SuitOf(card)]++;
            int best = 0;
            for (int suit = 1; suit < 4; ++suit) if (power[suit] > power[best]) best = suit;
            return best;
        }
        public static int ChooseCard(HokmGame game, int seat, int difficulty = Intermediate) =>
            ChooseCard(game.Snapshot(seat), difficulty, difficulty >= Hard ? game.PublicPlayedMask() : 0);
        // Replacement policy receives only the seat's private view and public trick.
        public static int ChooseCard(GameSnapshot snap, int difficulty = Intermediate)
            => ChooseCard(snap, difficulty, 0);

        private static int ChooseCard(GameSnapshot snap, int difficulty, ulong publicPlayed)
        {
            if (snap.phase != (int)GamePhase.Playing) throw new GameRuleException("No legal moves");
            int[] legal = ClassicRules.LegalCards(snap.hand, snap.ledSuit);
            if (legal.Length == 0) throw new GameRuleException("No legal moves");
            Array.Sort(legal, (a, b) => HokmGame.RankOf(a).CompareTo(HokmGame.RankOf(b)));
            if (difficulty >= Hard)
            {
                Array.Sort(legal, (a, b) => HokmGame.RankOf(a) == HokmGame.RankOf(b)
                    ? a.CompareTo(b) : HokmGame.RankOf(a).CompareTo(HokmGame.RankOf(b)));
                return ChooseHard(snap, legal, publicPlayed);
            }
            if (difficulty <= Beginner || snap.trick.Length == 0) return legal[0];
            int seat = snap.yourSeat;
            // Preserve stronger cards if partner is currently winning the trick.
            if (snap.trick.Length > 0)
            {
                int leadingSuit = HokmGame.SuitOf(snap.trick[0].card);
                int strongestSeat = snap.trick[0].seat;
                int strongestPower = -1;
                foreach (var p in snap.trick)
                {
                    int power = HokmGame.SuitOf(p.card) == snap.trump ? 100 + HokmGame.RankOf(p.card)
                        : HokmGame.SuitOf(p.card) == leadingSuit ? 20 + HokmGame.RankOf(p.card) : 0;
                    if (power > strongestPower) { strongestPower = power; strongestSeat = p.seat; }
                }
                if (HokmGame.TeamOf(strongestSeat) == HokmGame.TeamOf(seat)) return legal[0];
                foreach (int c in legal)
                {
                    int p = HokmGame.SuitOf(c) == snap.trump ? 100 + HokmGame.RankOf(c)
                        : HokmGame.SuitOf(c) == leadingSuit ? 20 + HokmGame.RankOf(c) : 0;
                    if (p > strongestPower) return c; // smallest winning card
                }
            }
            return legal[0];
        }
        // Hard considers visible high-card control. Unseen cards are treated as unknown;
        // it does not infer a hidden deal or read any other player's hand.
        private static int ChooseHard(GameSnapshot view, int[] legal, ulong known)
        {
            foreach (int card in view.hand) known |= 1UL << card;
            foreach (var play in view.trick) known |= 1UL << play.card;
            foreach (var play in view.lastTrick) known |= 1UL << play.card;

            if (view.trick.Length == 0)
            {
                // Cash the lowest visible top non-trump; otherwise keep trump for later.
                foreach (int card in legal)
                    if (HokmGame.SuitOf(card) != view.trump && !UnseenHigher(card, known)) return card;
                return Discard(legal, view.trump);
            }

            var best = view.trick[0];
            foreach (var play in view.trick)
                if (Power(play.card, view.ledSuit, view.trump) > Power(best.card, view.ledSuit, view.trump))
                    best = play;

            int bestPower = Power(best.card, view.ledSuit, view.trump);
            bool partnerAhead = HokmGame.TeamOf(best.seat) == HokmGame.TeamOf(view.yourSeat);
            if (partnerAhead)
            {
                // Don't waste a winner over partner except to cover a vulnerable trump
                // with a visible top trump when an opponent still plays after us.
                if (view.trick.Length == 2 && HokmGame.SuitOf(best.card) == view.trump && UnseenHigher(best.card, known))
                    foreach (int card in legal)
                        if (HokmGame.SuitOf(card) == view.trump &&
                            Power(card, view.ledSuit, view.trump) > bestPower && !UnseenHigher(card, known))
                            return card;
                return Discard(legal, view.trump);
            }

            if (view.trick.Length < 3)
                foreach (int card in legal)
                    if (Power(card, view.ledSuit, view.trump) > bestPower && !UnseenHigher(card, known))
                        return card;

            foreach (int card in legal)
                if (Power(card, view.ledSuit, view.trump) > bestPower) return card;
            return Discard(legal, view.trump);
        }

        private static int Discard(int[] legal, int trump)
        {
            foreach (int card in legal)
                if (HokmGame.SuitOf(card) != trump) return card;
            return legal[0];
        }

        private static int Power(int card, int ledSuit, int trump)
        {
            int suit = HokmGame.SuitOf(card);
            return suit == trump ? 100 + HokmGame.RankOf(card)
                : suit == ledSuit ? 20 + HokmGame.RankOf(card) : 0;
        }

        private static bool UnseenHigher(int card, ulong known)
        {
            int nextSuit = (HokmGame.SuitOf(card) + 1) * 13;
            for (int candidate = card + 1; candidate < nextSuit; ++candidate)
                if ((known & (1UL << candidate)) == 0) return true;
            return false;
        }
    }
}
