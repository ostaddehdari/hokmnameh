using Hokmnameh.Core;

namespace Hokmnameh.Api;

internal enum DecisionKindV1 { SelectTrump, PlayCard }
internal readonly record struct PublicDecisionPlayV1(int Seat, int Card);

// Keep the choice separate from the information visible before that choice.
// Neither record has an authority snapshot, seed, deck order, or final outcome.
internal sealed record DecisionObservationV1(long BeforeSequence, int Seat, int Round, int Hakem,
    DecisionKindV1 Kind, int? Trump, IReadOnlyList<int> Hand, IReadOnlyList<int> LegalChoices,
    IReadOnlyList<PublicDecisionPlayV1> EarlierRoundPlays)
{
    internal const string Format = "hokmnameh-decision-observation-v1";
}
internal sealed record ReviewedDecisionV1(DecisionObservationV1 Observation, int ChosenValue);

// Used only by the finished-match replay path. The collector emits one seat's
// genuine actions, but remembers all previously public card plays in that round.
internal sealed class FinishedDecisionCollectorV1(int seat)
{
    private readonly List<PublicDecisionPlayV1> _publicPlays = new();
    private readonly List<ReviewedDecisionV1> _decisions = new();

    internal void BeginRound() => _publicPlays.Clear();
    internal void CardRevealed(int actor, int card) => _publicPlays.Add(new(actor, card));

    internal void BeforeChoice(HokmGame game, MatchEventV1 move, DecisionKindV1 kind)
    {
        if (move.ActorSeat != seat) return;
        var view = game.Snapshot(seat);
        bool selectsTrump = kind == DecisionKindV1.SelectTrump;
        if (selectsTrump && view.hand.Length != ClassicRules.PreliminaryCardsPerSeat)
            throw new GameRuleException("The selected trump hand is not an initial packet");
        int[] legal = selectsTrump ? new[] { 0, 1, 2, 3 } : game.LegalCards(seat);
        _decisions.Add(new ReviewedDecisionV1(new DecisionObservationV1(
            move.Sequence - 1, seat, view.round, view.hakem, kind, selectsTrump ? null : view.trump,
            Array.AsReadOnly(view.hand), Array.AsReadOnly(legal),
            Array.AsReadOnly(_publicPlays.ToArray())), move.PublicValue!.Value));
    }

    internal IReadOnlyList<ReviewedDecisionV1> Finish() => _decisions.AsReadOnly();
}
