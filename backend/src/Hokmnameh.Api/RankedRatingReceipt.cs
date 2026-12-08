namespace Hokmnameh.Api;

internal readonly record struct RankedRatingChange(Guid AccountId, int CupsBefore, int CupsAfter);

internal readonly record struct RankedRatingHistoryRow(Guid MatchId, Guid ResultId, Guid AccountId,
    string SeasonId, string PolicyVersion, int CupsBefore, int CupsAfter);

internal enum RankedRatingWriteDecision { InsertWholeBatch, AlreadyRecorded, Conflict }

// Storage contract for a trusted, already-adjudicated ranked result. This creates
// no results and stores nothing. A persistence adapter must atomically lock one
// match and apply the four history rows and corresponding ladder updates.
internal sealed class RankedRatingReceipt
{
    private readonly RankedRatingHistoryRow[] _rows;
    public IReadOnlyList<RankedRatingHistoryRow> Rows { get; }

    private RankedRatingReceipt(RankedRatingHistoryRow[] rows)
    {
        _rows = rows;
        Rows = Array.AsReadOnly(rows);
    }

    public static RankedRatingReceipt FromAdjudicatedMatch(Guid matchId, Guid resultId,
        RankedSeasonWindow assignedSeason, string policyVersion, IReadOnlyList<RankedRatingChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyVersion);
        if (matchId == Guid.Empty || resultId == Guid.Empty)
            throw new ArgumentException("Canonical match and result identifiers are required.");
        if (assignedSeason.StartsAt == default || assignedSeason.StartsAt.Offset != TimeSpan.Zero ||
            assignedSeason.EndsBefore.Offset != TimeSpan.Zero ||
            assignedSeason != RankedSeasonPolicy.WindowContaining(assignedSeason.StartsAt))
            throw new ArgumentException("Expected a canonical UTC calendar quarter.", nameof(assignedSeason));
        if (changes.Count != 4) throw new ArgumentException("Expected four player changes.", nameof(changes));

        var rows = new RankedRatingHistoryRow[4];
        var accounts = new HashSet<Guid>();
        for (int i = 0; i < rows.Length; i++)
        {
            var change = changes[i];
            if (change.AccountId == Guid.Empty || !accounts.Add(change.AccountId) ||
                change.CupsBefore < 0 || change.CupsAfter < 0)
                throw new ArgumentException("Each player needs one valid, non-negative cup transition.", nameof(changes));
            rows[i] = new RankedRatingHistoryRow(matchId, resultId, change.AccountId, assignedSeason.Id,
                policyVersion, change.CupsBefore, change.CupsAfter);
        }
        Array.Sort(rows, (a, b) => a.AccountId.CompareTo(b.AccountId));
        return new RankedRatingReceipt(rows);
    }

    // The adapter must supply all committed history for this match, across
    // seasons and result IDs. Otherwise a renamed result could be applied twice.
    public RankedRatingWriteDecision CompareCommittedMatch(IReadOnlyCollection<RankedRatingHistoryRow> committed)
    {
        ArgumentNullException.ThrowIfNull(committed);
        if (committed.Count == 0) return RankedRatingWriteDecision.InsertWholeBatch;
        if (committed.Count != _rows.Length) return RankedRatingWriteDecision.Conflict;
        return new HashSet<RankedRatingHistoryRow>(committed).SetEquals(_rows)
            ? RankedRatingWriteDecision.AlreadyRecorded : RankedRatingWriteDecision.Conflict;
    }
}
