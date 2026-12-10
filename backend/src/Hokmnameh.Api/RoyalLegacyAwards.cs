namespace Hokmnameh.Api;

// An already published collection revision supplied by a trusted registry. Catalog
// publication, approval of collection sizes, story assets and prize delivery are separate.
internal sealed class RoyalCollectionRevision
{
    private readonly string[] _pieces;
    public string CollectionId { get; }
    public string Revision { get; }

    public RoyalCollectionRevision(string collectionId, string revision, IEnumerable<string> orderedPieces)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentNullException.ThrowIfNull(orderedPieces);
        _pieces = orderedPieces.ToArray();
        if (_pieces.Length == 0 || _pieces.Any(string.IsNullOrWhiteSpace) ||
            _pieces.Distinct(StringComparer.Ordinal).Count() != _pieces.Length)
            throw new ArgumentException("Collection needs distinct stable piece IDs.", nameof(orderedPieces));
        CollectionId = collectionId;
        Revision = revision;
    }

    internal bool ContainsPiece(string pieceId) =>
        Array.IndexOf(_pieces, pieceId) >= 0;

    internal string? NextUnowned(IEnumerable<string> ownedPieceIds)
    {
        var owned = new HashSet<string>(ownedPieceIds, StringComparer.Ordinal);
        return _pieces.FirstOrDefault(piece => !owned.Contains(piece));
    }
}

internal enum RoyalMatchMode { Ranked, Casual, Practice, Lan, Private, Sponsored }
internal enum RoyalAdjudicationStatus { PendingReview, Final, Voided }
internal enum RoyalAwardStatus { NotEligible, NoFocus, CollectionUnavailable, AlreadyComplete, Proposed, Replay, Conflict }

internal sealed record RoyalFocusAtStart(Guid MatchId, Guid AccountId, string CollectionId,
    string CollectionRevision, long FocusVersion, DateTimeOffset LockedAt);
internal sealed record RoyalResultSeat(Guid AccountId, int Team, bool OriginalHuman,
    bool ParticipationApproved, bool DeliberateLeave);

// Must come from the authoritative adjudication pipeline, not room JSON, an
// early MatchEnded notification, or data supplied by a device.
internal sealed record RoyalAdjudicatedMatch(Guid MatchId, Guid ResultId, RoyalMatchMode Mode,
    RoyalAdjudicationStatus Status, DateTimeOffset StartedAt, DateTimeOffset AdjudicatedAt,
    int WinningTeam, IReadOnlyList<RoyalResultSeat> Seats);

internal sealed record RoyalPieceAward(Guid MatchId, Guid ResultId, Guid AccountId, string CollectionId,
    string CollectionRevision, string PieceId, long FocusVersion);
internal readonly record struct RoyalAwardDecision(RoyalAwardStatus Status, RoyalPieceAward? Award = null);

internal static class RoyalLegacyAwards
{
    // Plans one non-tradable piece only. The caller must commit award and ownership together
    // under unique (match, player) and (player, collection, revision, piece) constraints,
    // re-read current ownership after a conflict, and publish only after durable commit.
    public static RoyalAwardDecision Plan(Guid accountId, RoyalAdjudicatedMatch match,
        RoyalFocusAtStart? focus, RoyalCollectionRevision? collection,
        IReadOnlyCollection<string> ownedPieceIds, RoyalPieceAward? previousAwardForMatch)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(ownedPieceIds);
        RoyalAwardDecision Reject(RoyalAwardStatus status) =>
            new(previousAwardForMatch is null ? status : RoyalAwardStatus.Conflict);

        if (accountId == Guid.Empty || match.MatchId == Guid.Empty || match.ResultId == Guid.Empty)
            return Reject(RoyalAwardStatus.NotEligible);

        if (match.Mode != RoyalMatchMode.Ranked || match.Status != RoyalAdjudicationStatus.Final ||
            match.StartedAt == default || match.StartedAt.Offset != TimeSpan.Zero ||
            match.AdjudicatedAt.Offset != TimeSpan.Zero || match.AdjudicatedAt <= match.StartedAt ||
            match.WinningTeam is < 0 or > 1 || match.Seats is null || match.Seats.Count != 4)
            return Reject(RoyalAwardStatus.NotEligible);

        var seats = match.Seats.ToArray();
        if (seats.Length != 4 || seats.Any(s => s is null || !s.OriginalHuman ||
                s.AccountId == Guid.Empty || s.Team is < 0 or > 1) ||
            seats.Select(s => s.AccountId).Distinct().Count() != 4 ||
            seats.Count(s => s.Team == 0) != 2)
            return Reject(RoyalAwardStatus.NotEligible);

        var winner = seats.FirstOrDefault(s => s.AccountId == accountId);
        if (winner is null || winner.Team != match.WinningTeam ||
            !winner.ParticipationApproved || winner.DeliberateLeave)
            return Reject(RoyalAwardStatus.NotEligible);

        if (focus is null || focus.MatchId != match.MatchId || focus.AccountId != accountId ||
            focus.FocusVersion <= 0 || focus.LockedAt != match.StartedAt ||
            focus.LockedAt.Offset != TimeSpan.Zero ||
            string.IsNullOrWhiteSpace(focus.CollectionId) || string.IsNullOrWhiteSpace(focus.CollectionRevision))
            return Reject(RoyalAwardStatus.NoFocus);

        if (collection is null ||
            !string.Equals(collection.CollectionId, focus.CollectionId, StringComparison.Ordinal) ||
            !string.Equals(collection.Revision, focus.CollectionRevision, StringComparison.Ordinal))
            return Reject(RoyalAwardStatus.CollectionUnavailable);

        if (previousAwardForMatch is { } previous)
        {
            // Validate the immutable inputs before replaying a receipt. Do not select
            // another piece from today's ownership or replace a contradicted receipt.
            return previous.MatchId == match.MatchId && previous.AccountId == accountId &&
                previous.ResultId == match.ResultId && previous.FocusVersion == focus.FocusVersion &&
                string.Equals(previous.CollectionId, collection.CollectionId, StringComparison.Ordinal) &&
                string.Equals(previous.CollectionRevision, collection.Revision, StringComparison.Ordinal) &&
                collection.ContainsPiece(previous.PieceId)
                ? new(RoyalAwardStatus.Replay, previous)
                : new(RoyalAwardStatus.Conflict);
        }

        var piece = collection.NextUnowned(ownedPieceIds);
        if (piece is null) return new(RoyalAwardStatus.AlreadyComplete);
        return new(RoyalAwardStatus.Proposed, new RoyalPieceAward(match.MatchId, match.ResultId,
            accountId, collection.CollectionId, collection.Revision, piece, focus.FocusVersion));
    }
}
