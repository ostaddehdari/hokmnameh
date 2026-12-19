using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Hokmnameh.Core;

namespace Hokmnameh.Api;

internal enum DecisionQualityHorizon { Round, Match }
internal enum DecisionCoachTip { OnlyLegalCard = 1, OpeningLead, FollowSuit, VoidInSuit, ChooseTrump }
internal readonly record struct DecisionOptionQuality(int Ordinal, bool Chosen, bool Best, DecisionInterval WinRate);
internal sealed record DecisionCoachChoice(int SelectedValue, int ModelBestValue, DecisionCoachTip Tip);

internal sealed record DecisionQualityEntry(long BeforeSequence, int Round, DecisionKindV1 Kind,
    DecisionQualityHorizon Horizon, string Model, int Samples, IReadOnlyList<DecisionOptionQuality> Options,
    DecisionInterval Headroom, DecisionPolicyEvidence Sensitivity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DecisionCoachChoice? Coach = null);
internal sealed record DecisionQualityMatchReport(string Model, long FinalSequence,
    int Observed, int Inspected, IReadOnlyList<DecisionQualityEntry> Decisions)
{
    // Stable interpretation metadata survives report cache/deserialization.
    // No interval is a calibrated probability of a player's actual skill.
    public string UncertaintyScope => "simulation-sampling-only";
    public string SensitivityMeaning => "separate-model-perturbations-not-causal-attribution";
    public bool UsesFinalOutcomeAsDecisionEvidence => false;
}

// For the finished-match worker, after its account/seat and pinned-replay
// checks. Only estimates and local option ordinals cross this boundary by
// default. Coach v3 additionally labels two validated own-seat choices.
internal static class DecisionQualityReport
{
    internal const string Version = "decision-quality-paired-v1";
    private const int DecisionsPerKind = 4;
    // The durable worker obtains its lease through the original-seat ACL.
    // It passes only the sealed replay for that exact match and event cursor.
    internal static DecisionQualityMatchReport? EvaluateFinished(DecisionReviewKey authorizedKey,
        Func<Guid, long, ReplayBundleV1> loadPinned, CancellationToken cancellation = default, bool includeCoach = false)
    {
        ArgumentNullException.ThrowIfNull(loadPinned);
        cancellation.ThrowIfCancellationRequested();
        if (authorizedKey.MatchId == Guid.Empty || authorizedKey.Seat is < 0 or > 3 ||
            authorizedKey.FinalSequence is < 1 or > DecisionReportStore.SequenceBudget)
            return null;

        IReadOnlyList<ReviewedDecisionV2> decisions;
        try
        {
            using var replay = loadPinned(authorizedKey.MatchId, authorizedKey.FinalSequence);
            if (replay.MatchId != authorizedKey.MatchId || replay.AuditSequence != authorizedKey.FinalSequence ||
                replay.Events.Count != authorizedKey.FinalSequence)
                return null;
            decisions = MatchReplay.ObserveFinishedMatch(replay, authorizedKey.Seat);
        }
        catch (Exception exception) when (exception is GameRuleException or CryptographicException)
        {
            return null;
        }

        // Stratified sampling includes trump when present and never scans all
        // decisions with expensive rollouts. Preserve chronological order.
        var selected = Spread(decisions, DecisionKindV1.PlayCard).Concat(Spread(decisions, DecisionKindV1.SelectTrump))
            .OrderBy(decision => decision.Observation.BeforeSequence).ToArray();
        var entries = new List<DecisionQualityEntry>(selected.Length);
        foreach (var decision in selected)
            if (Evaluate(decision, cancellation, includeCoach) is { } entry) entries.Add(entry);
        cancellation.ThrowIfCancellationRequested();
        return new(Version, authorizedKey.FinalSequence, decisions.Count, selected.Length, entries.AsReadOnly());
    }

    private static IEnumerable<ReviewedDecisionV2> Spread(IReadOnlyList<ReviewedDecisionV2> decisions, DecisionKindV1 kind)
    {
        var sameKind = decisions.Where(decision => decision.Observation.Kind == kind).ToArray();
        int inspect = Math.Min(DecisionsPerKind, sameKind.Length);
        for (int i = 0; i < inspect; i++) yield return sameKind[i * sameKind.Length / inspect];
    }

    internal static DecisionQualityEntry? Evaluate(ReviewedDecisionV2 decision, CancellationToken cancellation = default,
        bool includeCoach = false)
    {
        cancellation.ThrowIfCancellationRequested();
        var view = decision.Observation;
        if (view.BeforeSequence < 0 || view.Round < 1) return null;

        if (view.Kind == DecisionKindV1.PlayCard &&
            CardDecisionBaseline.Evaluate(decision, cancellation, includeSensitivity: true) is { Sensitivity: { } cardEvidence } card)
        {
            var options = card.Options.Select((option, i) => new DecisionOptionQuality(i, option.Card == card.ChosenCard,
                option.Card == card.BestCard, new(option.Estimate, option.Lower, option.Upper))).ToArray();
            DecisionCoachChoice? coach = includeCoach
                ? new(card.ChosenCard, card.BestCard, CardTip(view))
                : null;
            return new(view.BeforeSequence, view.Round, view.Kind, DecisionQualityHorizon.Round, card.Model,
                card.Samples, Array.AsReadOnly(options), new(card.EstimatedRegret, card.RegretLower, card.RegretUpper),
                cardEvidence, coach);
        }

        if (view.Kind == DecisionKindV1.SelectTrump &&
            TrumpDecisionBaseline.Evaluate(decision, cancellation, includeSensitivity: true) is { Sensitivity: { } trumpEvidence } trump)
        {
            var options = trump.Options.Select((option, i) => new DecisionOptionQuality(i, option.Trump == trump.ChosenTrump,
                option.Trump == trump.BestTrump, new(option.Estimate, option.Lower, option.Upper))).ToArray();
            DecisionCoachChoice? coach = includeCoach
                ? new(trump.ChosenTrump, trump.BestTrump, DecisionCoachTip.ChooseTrump)
                : null;
            return new(view.BeforeSequence, view.Round, view.Kind, DecisionQualityHorizon.Match, trump.Model,
                trump.Samples, Array.AsReadOnly(options), trump.Headroom, trumpEvidence, coach);
        }

        return null;
    }

    private static DecisionCoachTip CardTip(DecisionObservationV2 view)
    {
        if (view.LegalChoices.Count == 1) return DecisionCoachTip.OnlyLegalCard;
        int partialTrickSize = view.EarlierRoundPlays.Count % 4;
        if (partialTrickSize == 0) return DecisionCoachTip.OpeningLead;
        var led = view.EarlierRoundPlays[view.EarlierRoundPlays.Count - partialTrickSize].Card;
        int suit = HokmGame.SuitOf(led);
        return view.Hand.Any(card => HokmGame.SuitOf(card) == suit)
            ? DecisionCoachTip.FollowSuit : DecisionCoachTip.VoidInSuit;
    }
}
