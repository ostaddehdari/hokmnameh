namespace Hokmnameh.Api;

internal readonly record struct MatchSoftCoinPosting(Guid AccountId, Guid MatchId,
    Guid ResultId, DateTimeOffset AdjudicatedAt, long Amount);

internal enum MatchSoftCoinDecision { NotEligible, Conflict, AlreadyRecorded, CapReached, Proposed, Applied }

internal readonly record struct MatchSoftCoinPlan(MatchSoftCoinDecision Decision, MatchSoftCoinPosting? Posting = null);

// Pre-mint budget only. This is not a wallet or payout worker. The caller must
// already hold locks for the account/day and account/match and supply complete
// committed snapshots; writes to the budget and wallet must be atomic.
internal static class MatchSoftCoinBudget
{
    internal static MatchSoftCoinPlan Plan(Guid accountId, LuckyCardMatchEvidence evidence,
        long authorizedAmount, long authorizedDailyLimit,
        IReadOnlyCollection<MatchSoftCoinPosting>? committedForDay,
        IReadOnlyCollection<MatchSoftCoinPosting>? committedForMatch)
    {
        if (LuckyCardChargeEligibility.Evaluate(accountId, evidence) is not { } qualified)
            return new(MatchSoftCoinDecision.NotEligible);

        if (authorizedAmount <= 0 || authorizedDailyLimit <= 0 ||
            committedForDay is null || committedForMatch is null || committedForMatch.Count > 1)
            return new(MatchSoftCoinDecision.Conflict);

        var proposed = new MatchSoftCoinPosting(accountId, qualified.Key.MatchId, qualified.ResultId,
            qualified.AdjudicatedAt, authorizedAmount);
        DateTime day = proposed.AdjudicatedAt.UtcDateTime.Date;
        var seen = new HashSet<Guid>();
        bool seenInDay = false;
        long used = 0;
        foreach (var posting in committedForDay)
        {
            if (posting.AccountId != accountId || posting.MatchId == Guid.Empty || posting.ResultId == Guid.Empty ||
                posting.AdjudicatedAt == default || posting.AdjudicatedAt.Offset != TimeSpan.Zero ||
                posting.AdjudicatedAt.UtcDateTime.Date != day || posting.Amount <= 0 ||
                !seen.Add(posting.MatchId) || posting.Amount > long.MaxValue - used)
                return new(MatchSoftCoinDecision.Conflict);
            if (posting.MatchId == proposed.MatchId)
            {
                if (posting != proposed) return new(MatchSoftCoinDecision.Conflict);
                seenInDay = true;
            }
            used += posting.Amount;
        }

        // A replay cannot be reclassified into a new UTC day or result. The
        // all-days lookup and the daily snapshot must agree on an exact retry.
        if (committedForMatch.Count == 1)
            return seenInDay && committedForMatch.Single() == proposed
                ? new(MatchSoftCoinDecision.AlreadyRecorded) : new(MatchSoftCoinDecision.Conflict);
        if (seenInDay) return new(MatchSoftCoinDecision.Conflict);

        if (used >= authorizedDailyLimit || authorizedAmount > authorizedDailyLimit - used)
            return new(MatchSoftCoinDecision.CapReached);
        return new(MatchSoftCoinDecision.Proposed, proposed);
    }
}
