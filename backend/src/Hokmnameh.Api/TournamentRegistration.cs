namespace Hokmnameh.Api;

// An operator-published policy. A new revision is required if any term changes.
// Neither this contract nor the roster stores birth dates or region identifiers.
internal sealed record TournamentEntryPolicy(Guid TournamentId, int Revision, bool Published,
    DateTimeOffset OpensAt, DateTimeOffset ClosesAt, int Capacity, int MinimumLevel, int MinimumFairPlayCredit);
internal sealed record TournamentEligibility(Guid TournamentId, int PolicyRevision, Guid AccountId, int Level,
    int FairPlayCredit, bool VerifiedAgeEligible, bool VerifiedRegionEligible);
internal sealed record TournamentRosterSnapshot(Guid TournamentId, int PolicyRevision, long Version, int Occupied,
    Guid QueriedAccountId, Guid? ExistingRegistrationId);

internal enum TournamentEntryStatus
{
    InvalidSnapshot, NotPublished, AlreadyRegistered, NotOpen, Closed,
    AgeOrRegionNotVerified, LevelTooLow, FairPlayCreditTooLow, Full, Eligible
}

internal sealed record TournamentEntryDecision(TournamentEntryStatus Status, Guid? ExistingRegistrationId = null,
    TournamentSeatProposal? ProposedSeat = null);

// A proposal is not an entitlement. The future writer must compare both
// revisions, recheck the window and write reservation/account uniqueness
// atomically, or discard the proposal and evaluate against a new snapshot.
internal sealed record TournamentSeatProposal(Guid TournamentId, int PolicyRevision, long RosterVersion,
    Guid AccountId, DateTimeOffset ExpiresAt);

internal static class TournamentRegistration
{
    internal static TournamentEntryDecision Evaluate(TournamentEntryPolicy policy, TournamentEligibility eligibility,
        TournamentRosterSnapshot roster, DateTimeOffset now)
    {
        if (policy.TournamentId == Guid.Empty || policy.Revision <= 0 ||
            policy.ClosesAt <= policy.OpensAt || policy.Capacity <= 0 ||
            policy.MinimumLevel < 0 || policy.MinimumFairPlayCredit < 0 ||
            eligibility.TournamentId != policy.TournamentId || roster.TournamentId != policy.TournamentId ||
            eligibility.PolicyRevision != policy.Revision || roster.PolicyRevision != policy.Revision ||
            eligibility.AccountId == Guid.Empty || eligibility.AccountId != roster.QueriedAccountId ||
            eligibility.Level < 0 || eligibility.FairPlayCredit < 0 ||
            roster.Version < 0 || roster.Occupied < 0 || roster.Occupied > policy.Capacity ||
            roster.ExistingRegistrationId == Guid.Empty ||
            (roster.ExistingRegistrationId.HasValue && roster.Occupied == 0))
            return new(TournamentEntryStatus.InvalidSnapshot);

        if (!policy.Published) return new(TournamentEntryStatus.NotPublished);

        // A retry never takes a second seat, including after capacity was
        // reached or registration closed. No unrelated account ID is returned.
        if (roster.ExistingRegistrationId is { } existing)
            return new(TournamentEntryStatus.AlreadyRegistered, existing);
        if (now < policy.OpensAt) return new(TournamentEntryStatus.NotOpen);
        if (now >= policy.ClosesAt) return new(TournamentEntryStatus.Closed);
        if (!eligibility.VerifiedAgeEligible || !eligibility.VerifiedRegionEligible)
            return new(TournamentEntryStatus.AgeOrRegionNotVerified);
        if (eligibility.Level < policy.MinimumLevel) return new(TournamentEntryStatus.LevelTooLow);
        if (eligibility.FairPlayCredit < policy.MinimumFairPlayCredit)
            return new(TournamentEntryStatus.FairPlayCreditTooLow);
        if (roster.Occupied == policy.Capacity) return new(TournamentEntryStatus.Full);

        return new(TournamentEntryStatus.Eligible, ProposedSeat: new(policy.TournamentId, policy.Revision,
            roster.Version, eligibility.AccountId, policy.ClosesAt));
    }
}
