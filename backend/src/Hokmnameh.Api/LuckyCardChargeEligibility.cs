namespace Hokmnameh.Api;

// Trusted final result plus an explicit control-history attestation from the server.
// A missing attestation does not mean "no bots". Never bind this evidence to client input.
internal sealed record LuckyCardMatchEvidence(RoyalAdjudicatedMatch Result, bool? BotEverControlledSeat);
internal readonly record struct LuckyCardChargeKey(Guid AccountId, Guid MatchId);
internal sealed record LuckyCardChargeCandidate(LuckyCardChargeKey Key, Guid ResultId, DateTimeOffset AdjudicatedAt);

internal static class LuckyCardChargeEligibility
{
    // One source candidate per account and match, independent of win/loss. A future
    // transaction must deduplicate on Key, keep ResultId for audit, and reject a changed
    // result under that key unless separately reviewed. This does not mint or draw a reward.
    public static LuckyCardChargeCandidate? Evaluate(Guid accountId, LuckyCardMatchEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var match = evidence.Result;
        if (match is null || accountId == Guid.Empty || match.MatchId == Guid.Empty || match.ResultId == Guid.Empty ||
            match.Mode is not (RoyalMatchMode.Casual or RoyalMatchMode.Ranked) ||
            match.Status != RoyalAdjudicationStatus.Final || evidence.BotEverControlledSeat != false ||
            match.StartedAt == default || match.StartedAt.Offset != TimeSpan.Zero ||
            match.AdjudicatedAt.Offset != TimeSpan.Zero || match.AdjudicatedAt <= match.StartedAt ||
            match.WinningTeam is < 0 or > 1 || match.Seats is null || match.Seats.Count != 4)
            return null;

        var seats = match.Seats.ToArray();
        if (seats.Length != 4 || seats.Any(s => s is null || !s.OriginalHuman || s.AccountId == Guid.Empty ||
            s.Team is < 0 or > 1) || seats.Select(s => s.AccountId).Distinct().Count() != 4 ||
            seats.Count(s => s.Team == 0) != 2)
            return null;

        var participant = seats.FirstOrDefault(s => s.AccountId == accountId);
        if (participant is null || !participant.ParticipationApproved || participant.DeliberateLeave)
            return null;

        return new LuckyCardChargeCandidate(new LuckyCardChargeKey(accountId, match.MatchId),
            match.ResultId, match.AdjudicatedAt);
    }
}
