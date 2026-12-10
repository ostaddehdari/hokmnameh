namespace Hokmnameh.Api;

// This view contains public league/cup fields for the authenticated player's
// own season only. It never contains account IDs, receipt IDs, or player MMR.
internal readonly record struct RankedSeasonSummary(
    string SeasonId, DateTimeOffset StartsAt, DateTimeOffset EndsBefore,
    string LeaguePolicyVersion, RankedLeague League, int Cups,
    int? RecordedResults, long? NetRecordedCupChange);

internal static class RankedSeasonReport
{
    // A caller must scope its authoritative ladder and complete result history
    // to the authenticated player in a single consistent read. A null history
    // means unavailable, while an explicitly supplied empty history means zero.
    internal static RankedSeasonSummary ForOwnAccount(Guid accountId, RankedSeasonWindow season,
        RankedLadderState ladder, RankedSeasonPolicy policy,
        IReadOnlyCollection<RankedRatingHistoryRow>? committedHistory)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (accountId == Guid.Empty || ladder.AccountId != accountId || ladder.Cups < 0 ||
            !string.Equals(ladder.SeasonId, season.Id, StringComparison.Ordinal))
            throw new ArgumentException("Expected a valid ladder for the current player and requested season.", nameof(ladder));
        if (season.StartsAt == default || season.StartsAt.Offset != TimeSpan.Zero ||
            season.EndsBefore.Offset != TimeSpan.Zero ||
            season != RankedSeasonPolicy.WindowContaining(season.StartsAt))
            throw new ArgumentException("Expected a canonical UTC calendar quarter.", nameof(season));

        int? recorded = null;
        long? movement = null;
        if (committedHistory is not null)
        {
            long sum = 0;
            var matches = new HashSet<Guid>();
            foreach (var row in committedHistory)
            {
                if (row.AccountId != accountId ||
                    !string.Equals(row.SeasonId, season.Id, StringComparison.Ordinal) ||
                    row.MatchId == Guid.Empty || row.ResultId == Guid.Empty ||
                    string.IsNullOrWhiteSpace(row.PolicyVersion) ||
                    row.CupsBefore < 0 || row.CupsAfter < 0 || !matches.Add(row.MatchId))
                    throw new ArgumentException("Expected unique committed results for this account and season.",
                        nameof(committedHistory));
                sum += (long)row.CupsAfter - row.CupsBefore;
            }
            recorded = matches.Count;
            movement = sum;
        }

        return new RankedSeasonSummary(season.Id, season.StartsAt, season.EndsBefore, policy.Version,
            policy.LeagueFor(ladder.Cups), ladder.Cups, recorded, movement);
    }
}
