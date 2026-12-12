using Hokmnameh.Core;

namespace Hokmnameh.Api;

internal readonly record struct TrumpMatchEstimate(int Trump, double Estimate, double Lower, double Upper);
internal sealed record TrumpDecisionBaselineResult(string Model, int Samples, int ChosenTrump, int BestTrump,
    IReadOnlyList<TrumpMatchEstimate> Options, DecisionInterval Headroom, DecisionPolicyEvidence? Sensitivity);

// Retrospective only. The public pre-selection score and the actor's first
// five are the only match-specific inputs to the hypothetical deals.
internal static class TrumpDecisionBaseline
{
    private const int Seats = 4;
    private const int DeckSize = Seats * ClassicRules.CardsPerSeat;
    private const int Samples = 128;
    internal const string Version = "classic-match-uniform-first-five-low-rank-v1";

    internal static TrumpDecisionBaselineResult? Evaluate(ReviewedDecisionV2 decision,
        CancellationToken cancellation = default, bool includeSensitivity = false)
    {
        cancellation.ThrowIfCancellationRequested();
        var view = decision.Observation;
        if (view.Kind != DecisionKindV1.SelectTrump || view.Trump.HasValue ||
            view.Seat is < 0 or >= Seats || view.Hakem != view.Seat ||
            view.Team0Points is < 0 or >= ClassicRules.MatchTargetPoints ||
            view.Team1Points is < 0 or >= ClassicRules.MatchTargetPoints ||
            view.EarlierRoundPlays.Count != 0 || view.Hand.Count != ClassicRules.PreliminaryCardsPerSeat ||
            view.Hand.Any(card => card is < 0 or >= DeckSize) || view.Hand.Distinct().Count() != view.Hand.Count ||
            !view.LegalChoices.OrderBy(suit => suit).SequenceEqual(Enumerable.Range(0, Seats)) ||
            decision.ChosenValue is < 0 or >= Seats)
            return null;

        var unknown = Enumerable.Range(0, DeckSize).Except(view.Hand).ToArray();
        // Common worlds across suit choices, including the later rounds.
        // None of these synthetic seeds is read from the real match.
        var random = new Random(79243);
        var wins = new int[Seats];
        var paired = new PairedWinChanges[Seats];
        var ownPolicy = new PairedWinChanges();
        var partnerPolicy = new PairedWinChanges();
        int chosen = decision.ChosenValue, team = HokmGame.TeamOf(view.Seat), partner = (view.Seat + 2) % Seats;
        for (int sample = 0; sample < Samples; sample++)
        {
            cancellation.ThrowIfCancellationRequested();
            var tail = (int[])unknown.Clone();
            random.Shuffle(tail.AsSpan());
            var current = Deal(view.Hand.Concat(tail).ToArray(), view.Hakem);
            int nextRoundSeed = random.Next();
            bool chosenWon = SimulateMatch(view, current, chosen, nextRoundSeed) == team;
            if (chosenWon) wins[chosen]++;
            for (int suit = 0; suit < Seats; suit++)
            {
                if (suit == chosen) continue;
                bool won = SimulateMatch(view, current, suit, nextRoundSeed) == team;
                if (won) wins[suit]++;
                paired[suit].Add(chosenWon, won);
            }
            if (includeSensitivity)
            {
                ownPolicy.Add(chosenWon, SimulateMatch(view, current, chosen, nextRoundSeed, view.Seat) == team);
                partnerPolicy.Add(chosenWon, SimulateMatch(view, current, chosen, nextRoundSeed, partner) == team);
            }
        }

        int best = 0;
        var estimates = new TrumpMatchEstimate[Seats];
        for (int suit = 0; suit < Seats; suit++)
        {
            var (p, lower, upper) = BaselineRound.WinInterval(wins[suit], Samples);
            estimates[suit] = new(suit, p, lower, upper);
            if (wins[suit] > wins[best]) best = suit;
        }
        DecisionPolicyEvidence? evidence = includeSensitivity
            ? PairedWinChanges.Evidence(wins[chosen], Samples, ownPolicy, partnerPolicy) : null;
        return new(Version, Samples, chosen, best, Array.AsReadOnly(estimates),
            paired[best].Interval(Samples, Seats - 1, nonNegative: true), evidence);
    }

    private static int SimulateMatch(DecisionObservationV2 view, List<int>[] current, int trump, int futureSeed,
        int? intermediateSeat = null)
    {
        int hakem = view.Hakem;
        var score = new[] { view.Team0Points, view.Team1Points };
        var random = new Random(futureSeed);
        var deck = new int[DeckSize];
        int roundsRemaining = 2 * ClassicRules.MatchTargetPoints - 1 - score[0] - score[1];
        for (int i = 0; i < roundsRemaining; i++)
        {
            var result = BaselineRound.Play(current, new List<CardPlayed>(Seats), new[] { 0, 0 }, trump, hakem,
                intermediateSeat: intermediateSeat);
            score[result.WinnerTeam] += ClassicRules.RoundPoints(result.WinnerTeam, HokmGame.TeamOf(hakem), result.LosingTricks);
            if (score[result.WinnerTeam] >= ClassicRules.MatchTargetPoints) return result.WinnerTeam;
            if (i + 1 == roundsRemaining) break;
            hakem = ClassicRules.NextHakem(hakem, result.WinnerTeam);
            for (int card = 0; card < DeckSize; card++) deck[card] = card;
            random.Shuffle(deck.AsSpan());
            current = Deal(deck, hakem);
            trump = HokmBot.PickTrump(new GameSnapshot
            {
                hand = current[hakem].Take(ClassicRules.PreliminaryCardsPerSeat).ToArray()
            });
        }
        throw new InvalidOperationException("Classic match did not finish in its scoring bound.");
    }

    private static List<int>[] Deal(int[] deck, int hakem)
    {
        var hands = Enumerable.Range(0, Seats).Select(_ => new List<int>(ClassicRules.CardsPerSeat)).ToArray();
        int cursor = 0;
        for (int stage = 0; stage < 3; stage++)
            for (int offset = 0; offset < Seats; offset++)
            {
                var hand = hands[E04DealPlan.Seat(hakem, offset)];
                for (int i = 0; i < E04DealPlan.PacketSize(stage); i++) hand.Add(deck[cursor++]);
            }
        return hands;
    }
}
