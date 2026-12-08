using Hokmnameh.Core;

namespace Hokmnameh.Api;

internal readonly record struct CardRoundEstimate(int Card, double Estimate, double Lower, double Upper);
internal sealed record CardDecisionBaselineResult(string Model, int Samples, int ChosenCard, int BestCard,
    IReadOnlyList<CardRoundEstimate> Options, double EstimatedRegret, double RegretLower, double RegretUpper);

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

    internal static CardDecisionBaselineResult? Evaluate(ReviewedDecisionV2 decision)
    {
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
        for (int sample = 0; sample < SampleCount; sample++)
        {
            var hands = deals.Draw(random);
            hands[turn].AddRange(view.Hand);
            for (int i = 0; i < options.Length; i++)
                if (BaselineRound.Play(hands, trick, tricksWon, trump, turn, options[i]).WinnerTeam == HokmGame.TeamOf(turn))
                    wins[i]++;
        }

        int best = 0;
        var estimates = new CardRoundEstimate[options.Length];
        for (int i = 0; i < options.Length; i++)
        {
            if (wins[i] > wins[best]) best = i;
            estimates[i] = Wilson(options[i], wins[i]);
        }

        double regret = (wins[best] - wins[chosen]) / (double)SampleCount;
        // The paired per-world differences lie in [-1, 1]. A simultaneous
        // Hoeffding bound accounts for choosing the best after sampling.
        double width = options.Length == 1 ? 0 :
            Math.Sqrt(2 * Math.Log(2 * (options.Length - 1) / 0.05) / SampleCount);
        return new(Version, SampleCount, options[chosen], options[best], Array.AsReadOnly(estimates), regret,
            Math.Max(0, regret - width), Math.Min(1, regret + width));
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
        int[] won, int trump, int seat, int? forcedCard = null)
    {
        var hands = sampled.Select(hand => new List<int>(hand)).ToArray();
        var trick = new List<CardPlayed>(partial);
        var score = (int[])won.Clone();
        while (true)
        {
            // The policy only has this seat's hypothetical hand and public lead.
            int card = forcedCard ?? ClassicRules.LegalCards(hands[seat],
                trick.Count == 0 ? -1 : HokmGame.SuitOf(trick[0].card))
                .MinBy(value => (HokmGame.RankOf(value), value));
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

    internal static (double Estimate, double Lower, double Upper) WinInterval(int wins, int samples)
    {
        const double z = 1.959963984540054;
        double p = wins / (double)samples, correction = z * z / samples, scale = 1 + correction;
        double middle = (p + correction / 2) / scale;
        double half = z * Math.Sqrt((p * (1 - p) + correction / 4) / samples) / scale;
        return (p, Math.Max(0, middle - half), Math.Min(1, middle + half));
    }
}
