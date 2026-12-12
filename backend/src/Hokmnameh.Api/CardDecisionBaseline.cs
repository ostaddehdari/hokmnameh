using Hokmnameh.Core;

namespace Hokmnameh.Api;

internal readonly record struct CardRoundEstimate(int Card, double Estimate, double Lower, double Upper);
internal sealed record CardDecisionBaselineResult(string Model, int Samples, int ChosenCard, int BestCard,
    IReadOnlyList<CardRoundEstimate> Options, double EstimatedRegret, double RegretLower, double RegretUpper,
    DecisionPolicyEvidence? Sensitivity);

// Internal post-match research model. Guessed hands never leave this class.
// The model scores a single ROUND with a fixed, seat-local rollout policy; it
// neither predicts real players nor reads the subsequent replay or its result.
internal static class CardDecisionBaseline
{
    private const int Seats = 4;
    private const int PerSeat = ClassicRules.CardsPerSeat;
    private const int DeckSize = Seats * PerSeat;
    private const int SampleCount = 128;
    internal const string Version = "classic-round-uniform-low-rank-v1";

    internal static CardDecisionBaselineResult? Evaluate(ReviewedDecisionV2 decision,
        CancellationToken cancellation = default, bool includeSensitivity = false)
    {
        cancellation.ThrowIfCancellationRequested();
        var view = decision.Observation;
        if (view.Kind != DecisionKindV1.PlayCard || view.Trump is not int trump || trump is < 0 or >= Seats ||
            view.Seat is < 0 or >= Seats || view.Hakem is < 0 or >= Seats ||
            view.Hand.Count is < 1 or > PerSeat || view.EarlierRoundPlays.Count >= DeckSize)
            return null;

        var seen = new bool[DeckSize];
        var voidSuits = new int[Seats];
        var left = Enumerable.Repeat(PerSeat, Seats).ToArray();
        var trick = new List<CardPlayed>(Seats);
        var tricksWon = new int[2];
        int turn = view.Hakem;
        foreach (var play in view.EarlierRoundPlays)
        {
            if (play.Seat != turn || play.Card is < 0 or >= DeckSize || seen[play.Card] || --left[turn] < 0)
                return null;
            int suit = HokmGame.SuitOf(play.Card);
            if ((voidSuits[turn] & (1 << suit)) != 0) return null;
            if (trick.Count != 0 && HokmGame.SuitOf(trick[0].card) != suit)
                voidSuits[turn] |= 1 << HokmGame.SuitOf(trick[0].card);
            seen[play.Card] = true;
            trick.Add(new CardPlayed(turn, play.Card));
            if (trick.Count < Seats) { turn = (turn + 1) % Seats; continue; }

            turn = HokmGame.DetermineTrickWinner(trick, trump);
            if (++tricksWon[HokmGame.TeamOf(turn)] == ClassicRules.TricksToWinRound) return null;
            trick.Clear();
        }
        if (turn != view.Seat || left[turn] != view.Hand.Count) return null;
        foreach (int card in view.Hand)
        {
            if (card is < 0 or >= DeckSize || seen[card] || (voidSuits[turn] & (1 << HokmGame.SuitOf(card))) != 0)
                return null;
            seen[card] = true;
        }

        int[] options = ClassicRules.LegalCards(view.Hand.ToArray(),
            trick.Count == 0 ? -1 : HokmGame.SuitOf(trick[0].card)).OrderBy(card => card).ToArray();
        if (!options.SequenceEqual(view.LegalChoices.OrderBy(card => card))) return null;
        int chosen = Array.IndexOf(options, decision.ChosenValue);
        if (chosen < 0) return null;

        int[] other = Enumerable.Range(0, Seats).Where(seat => seat != turn).ToArray();
        int[] unseen = Enumerable.Range(0, DeckSize).Where(card => !seen[card]).ToArray();
        if (unseen.Length != other.Sum(seat => left[seat])) return null;
        var deals = new ConditionalDeals(unseen, other, left, voidSuits);
        if (!deals.HasCompletion) return null;

        // Shared random worlds give pairwise comparisons the same public
        // evidence, without deriving a seed from an actual match.
        var random = new Random(137035);
        var wins = new int[options.Length];
        var paired = new PairedWinChanges[options.Length];
        var ownPolicy = new PairedWinChanges();
        var partnerPolicy = new PairedWinChanges();
        int team = HokmGame.TeamOf(turn), partner = (turn + 2) % Seats;
        for (int sample = 0; sample < SampleCount; sample++)
        {
            cancellation.ThrowIfCancellationRequested();
            var hands = deals.Draw(random);
            hands[turn].AddRange(view.Hand);
            bool chosenWon = BaselineRound.Play(hands, trick, tricksWon, trump, turn, options[chosen]).WinnerTeam == team;
            if (chosenWon) wins[chosen]++;
            for (int i = 0; i < options.Length; i++)
            {
                if (i == chosen) continue;
                bool won = BaselineRound.Play(hands, trick, tricksWon, trump, turn, options[i]).WinnerTeam == team;
                if (won) wins[i]++;
                paired[i].Add(chosenWon, won);
            }
            if (includeSensitivity)
            {
                ownPolicy.Add(chosenWon,
                    BaselineRound.Play(hands, trick, tricksWon, trump, turn, options[chosen], turn).WinnerTeam == team);
                partnerPolicy.Add(chosenWon,
                    BaselineRound.Play(hands, trick, tricksWon, trump, turn, options[chosen], partner).WinnerTeam == team);
            }
        }

        int best = 0;
        var estimates = new CardRoundEstimate[options.Length];
        for (int i = 0; i < options.Length; i++)
        {
            if (wins[i] > wins[best]) best = i;
            estimates[i] = Wilson(options[i], wins[i]);
        }

        var headroom = paired[best].Interval(SampleCount, options.Length - 1, nonNegative: true);
        DecisionPolicyEvidence? evidence = includeSensitivity
            ? PairedWinChanges.Evidence(wins[chosen], SampleCount, ownPolicy, partnerPolicy) : null;
        return new(Version, SampleCount, options[chosen], options[best], Array.AsReadOnly(estimates),
            headroom.Estimate, headroom.Lower, headroom.Upper, evidence);
    }

    private static CardRoundEstimate Wilson(int card, int wins)
    {
        var (p, lower, upper) = BaselineRound.WinInterval(wins, SampleCount);
        return new(card, p, lower, upper);
    }

    private sealed class ConditionalDeals(int[] cards, int[] seats, int[] remaining, int[] voidSuits)
    {
        // With a fixed card order, the remaining seat sizes identify the
        // suffix. At most 14^3 states and 3^39 possible assignments (< Int64).
        private readonly Dictionary<(int A, int B, int C), long> _counts = new();
        private int[] Sizes() => seats.Select(seat => remaining[seat]).ToArray();
        internal bool HasCompletion => Count(0, Sizes()) > 0;
        private bool Allowed(int index, int bin, int[] sizes) =>
            sizes[bin] > 0 && (voidSuits[seats[bin]] & (1 << HokmGame.SuitOf(cards[index]))) == 0;

        private long Count(int index, int[] sizes)
        {
            if (index == cards.Length) return 1;
            var key = (sizes[0], sizes[1], sizes[2]);
            if (_counts.TryGetValue(key, out long cached)) return cached;
            long total = 0;
            for (int bin = 0; bin < sizes.Length; bin++)
            {
                if (!Allowed(index, bin, sizes)) continue;
                sizes[bin]--;
                total += Count(index + 1, sizes);
                sizes[bin]++;
            }
            _counts.Add(key, total);
            return total;
        }

        internal List<int>[] Draw(Random random)
        {
            var hands = Enumerable.Range(0, Seats).Select(_ => new List<int>(PerSeat)).ToArray();
            int[] sizes = Sizes();
            for (int index = 0; index < cards.Length; index++)
            {
                long pick = random.NextInt64(Count(index, sizes));
                for (int bin = 0; bin < sizes.Length; bin++)
                {
                    if (!Allowed(index, bin, sizes)) continue;
                    sizes[bin]--;
                    long weight = Count(index + 1, sizes);
                    if (pick < weight)
                    {
                        hands[seats[bin]].Add(cards[index]);
                        break;
                    }
                    pick -= weight;
                    sizes[bin]++;
                }
            }
            return hands;
        }
    }
}

// Shared research policy for card and trump estimates. No authoritative state.
internal static class BaselineRound
{
    private const int Seats = 4;
    internal static (int WinnerTeam, int LosingTricks) Play(List<int>[] sampled, List<CardPlayed> partial,
        int[] won, int trump, int seat, int? forcedCard = null, int? intermediateSeat = null)
    {
        var hands = sampled.Select(hand => new List<int>(hand)).ToArray();
        var trick = new List<CardPlayed>(partial);
        var score = (int[])won.Clone();
        while (true)
        {
            // Both policies have only the acting seat's synthetic hand and
            // public trick. The selected initial action is always kept fixed.
            int card = forcedCard ?? Choose(hands[seat], trick, trump, seat, seat == intermediateSeat);
            forcedCard = null;
            hands[seat].Remove(card);
            trick.Add(new CardPlayed(seat, card));
            if (trick.Count == Seats)
            {
                seat = HokmGame.DetermineTrickWinner(trick, trump);
                int winner = HokmGame.TeamOf(seat);
                if (++score[winner] == ClassicRules.TricksToWinRound) return (winner, score[1 - winner]);
                trick.Clear();
            }
            else seat = (seat + 1) % Seats;
        }
    }

    private static int Choose(List<int> hand, List<CardPlayed> trick, int trump, int seat, bool intermediate)
    {
        int lead = trick.Count == 0 ? -1 : HokmGame.SuitOf(trick[0].card);
        if (intermediate)
            return HokmBot.ChooseCard(new GameSnapshot
            {
                phase = (int)GamePhase.Playing, yourSeat = seat, trump = trump, ledSuit = lead,
                hand = hand.ToArray(), trick = trick.ToArray()
            }, HokmBot.Intermediate);
        return ClassicRules.LegalCards(hand, lead).MinBy(value => (HokmGame.RankOf(value), value));
    }

    internal static (double Estimate, double Lower, double Upper) WinInterval(int wins, int samples)
    {
        const double z = 1.959963984540054;
        double p = wins / (double)samples, correction = z * z / samples, scale = 1 + correction;
        double middle = (p + correction / 2) / scale;
        double half = z * Math.Sqrt((p * (1 - p) + correction / 4) / samples) / scale;
        return (p, Math.Max(0, middle - half), Math.Min(1, middle + half));
    }
}
