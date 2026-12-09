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
            // Equal ranks have one canonical suit/card tie-break at every level;
            // a private hand's presentation/deal order must not affect a decision.
            Array.Sort(legal, (a, b) => HokmGame.RankOf(a) == HokmGame.RankOf(b)
                ? a.CompareTo(b) : HokmGame.RankOf(a).CompareTo(HokmGame.RankOf(b)));
            if (difficulty >= Hard) return ChooseHard(snap, legal, publicPlayed);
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
                // Cash a controlled non-trump only when the last public trick does
                // not show a remaining opponent already void in that suit.
                foreach (int card in legal)
                    if (HokmGame.SuitOf(card) != view.trump && !UnseenHigher(card, known) &&
                        !ObservedRuffRisk(view, HokmGame.SuitOf(card), known)) return card;
                return Discard(legal, view.trump, known);
            }

            var best = view.trick[0];
            foreach (var play in view.trick)
                if (Power(play.card, view.ledSuit, view.trump) > Power(best.card, view.ledSuit, view.trump))
                    best = play;

            int bestPower = Power(best.card, view.ledSuit, view.trump);
            bool partnerAhead = HokmGame.TeamOf(best.seat) == HokmGame.TeamOf(view.yourSeat);
            if (partnerAhead)
            {
                // Third hand can protect partner's vulnerable winner against the last
                // opponent. Keep the existing trump cover; cover a side suit only
                // when this trick wins the round and there is no observed ruff risk.
                int winningSuit = HokmGame.SuitOf(best.card);
                int team = HokmGame.TeamOf(view.yourSeat);
                bool closingTrick = view.tricksWon is { Length: 2 } &&
                    view.tricksWon[team] == ClassicRules.TricksToWinRound - 1;
                if (view.trick.Length == 2 && UnseenHigher(best.card, known) &&
                    (winningSuit == view.trump ||
                     (closingTrick && !ObservedRuffRisk(view, winningSuit, known))))
                    foreach (int card in legal)
                        if (HokmGame.SuitOf(card) == winningSuit &&
                            Power(card, view.ledSuit, view.trump) > bestPower && !UnseenHigher(card, known))
                            return card;
                return Discard(legal, view.trump, known);
            }

            if (view.trick.Length < 3)
                foreach (int card in legal)
                    if (Power(card, view.ledSuit, view.trump) > bestPower && !UnseenHigher(card, known) &&
                        !ObservedRuffRisk(view, HokmGame.SuitOf(card), known))
                        return card;

            foreach (int card in legal)
                if (Power(card, view.ledSuit, view.trump) > bestPower) return card;
            return Discard(legal, view.trump, known);
        }

        private static int Discard(int[] legal, int trump, ulong known)
        {
            // Keep both trumps and controlled non-trumps when a cheap
            // unprotected non-trump can legally be discarded instead.
            foreach (int card in legal)
                if (HokmGame.SuitOf(card) != trump && UnseenHigher(card, known)) return card;
            foreach (int card in legal)
                if (HokmGame.SuitOf(card) != trump) return card;
            return legal[0];
        }

        // Failure to follow suit is public evidence of a void for this round.
        // The host tracks this from its public plays across the round; the last
        // trick remains a fallback for an older seat snapshot lacking the field.
        // A void is a ruff risk, never proof that the opponent holds a trump.
        private static bool ObservedRuffRisk(GameSnapshot view, int suit, ulong known)
        {
            if (view.trump < 0 || view.trump > 3 || suit == view.trump) return false;

            const ulong suitMask = (1UL << 13) - 1;
            ulong trumpMask = suitMask << (view.trump * 13);
            if ((known & trumpMask) == trumpMask) return false;

            int remaining = 3 - view.trick.Length;
            for (int offset = 1; offset <= remaining; ++offset)
            {
                int seat = (view.yourSeat + offset) % 4;
                if (HokmGame.TeamOf(seat) == HokmGame.TeamOf(view.yourSeat)) continue;
                if (view.observedVoidSuits is { Length: 4 } &&
                    (view.observedVoidSuits[seat] & (1 << suit)) != 0) return true;
                if (view.lastTrick.Length != 4 ||
                    HokmGame.SuitOf(view.lastTrick[0].card) != suit) continue;
                foreach (var play in view.lastTrick)
                    if (play.seat == seat && HokmGame.SuitOf(play.card) != suit) return true;
            }
            return false;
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
