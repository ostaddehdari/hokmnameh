namespace Hokmnameh.Api;

internal enum SocialClubRole { Member = 0, Leader = 1 }
internal enum SocialClubAction { Create = 0, Invite = 1, Accept = 2, Decline = 3, RevokeInvite = 4, Leave = 5, Remove = 6, Transfer = 7 }
internal sealed record SocialClubMember(Guid AccountId, SocialClubRole Role, DateTimeOffset JoinedAt);
internal sealed record SocialClubInvite(Guid InvitationId, Guid Invitee, Guid IssuedBy, DateTimeOffset ExpiresBefore);
internal sealed record SocialClubAudit(Guid EventId, Guid ClubId, SocialClubAction Action, Guid Actor,
    Guid Subject, Guid? InvitationId, long PreviousVersion, long Version, DateTimeOffset OccurredAt);
internal sealed record SocialClubChange(SocialClub Club, SocialClubAudit Audit);

// A club's authoritative internal membership snapshot. It is never serialized
// as a public profile. Persist version-matched changes and audit in one transaction;
// a creation entitlement and moderation of the name are separate checks.
internal sealed class SocialClub
{
    internal Guid ClubId { get; }
    internal string Name { get; }
    internal long Version { get; }
    internal bool Closed { get; }
    internal DateTimeOffset ChangedAt { get; }
    internal IReadOnlyDictionary<Guid, SocialClubMember> Members { get; }
    internal IReadOnlyDictionary<Guid, SocialClubInvite> Invitations { get; }

    private SocialClub(Guid clubId, string name, long version, bool closed, DateTimeOffset changedAt,
        Dictionary<Guid, SocialClubMember> members, Dictionary<Guid, SocialClubInvite> invitations)
    {
        ClubId = clubId; Name = name; Version = version; Closed = closed; ChangedAt = changedAt;
        Members = new System.Collections.ObjectModel.ReadOnlyDictionary<Guid, SocialClubMember>(members);
        Invitations = new System.Collections.ObjectModel.ReadOnlyDictionary<Guid, SocialClubInvite>(invitations);
    }

    // The caller must supply an approved name and a checked creation entitlement;
    // this is not an economy operation and no member payment is accepted.
    internal static SocialClubChange? Create(Guid clubId, string approvedName, Guid authorizedCreator,
        Guid eventId, DateTimeOffset utcNow)
    {
        if (clubId == Guid.Empty || authorizedCreator == Guid.Empty || eventId == Guid.Empty || !Utc(utcNow) ||
            !ValidName(approvedName))
            return null;
        var club = new SocialClub(clubId, approvedName, 1, false, utcNow,
            new() { [authorizedCreator] = new(authorizedCreator, SocialClubRole.Leader, utcNow) }, new());
        return new(club, new(eventId, clubId, SocialClubAction.Create, authorizedCreator,
            authorizedCreator, null, 0, 1, utcNow));
    }

    internal static SocialClub? FromCommitted(Guid clubId, string approvedName, long version, bool closed,
        DateTimeOffset changedAt, IReadOnlyCollection<SocialClubMember>? members,
        IReadOnlyCollection<SocialClubInvite>? invitations)
    {
        if (clubId == Guid.Empty || !ValidName(approvedName) || version <= 0 || !Utc(changedAt) ||
            members is null || invitations is null)
            return null;
        var roster = new Dictionary<Guid, SocialClubMember>();
        foreach (var member in members)
            if (member is null || member.AccountId == Guid.Empty || !Enum.IsDefined(member.Role) ||
                !Utc(member.JoinedAt) || member.JoinedAt > changedAt || !roster.TryAdd(member.AccountId, member))
                return null;
        var pending = new Dictionary<Guid, SocialClubInvite>();
        var inviteIds = new HashSet<Guid>();
        foreach (var invite in invitations)
            if (invite is null || invite.InvitationId == Guid.Empty || invite.Invitee == Guid.Empty ||
                roster.ContainsKey(invite.Invitee) || !Utc(invite.ExpiresBefore) ||
                !roster.TryGetValue(invite.IssuedBy, out var issuer) || issuer.Role != SocialClubRole.Leader ||
                !inviteIds.Add(invite.InvitationId) || !pending.TryAdd(invite.Invitee, invite))
                return null;
        if (closed ? roster.Count != 0 || pending.Count != 0 :
            roster.Values.Count(m => m.Role == SocialClubRole.Leader) != 1)
            return null;
        return new(clubId, approvedName, version, closed, changedAt, roster, pending);
    }

    // The caller supplies the exact two-account pair and a separately authorized
    // club-invitation eligibility decision. Friend-request consent is not club
    // consent. A cross-account block always prevents delivery or acceptance.
    internal SocialClubChange? Invite(Guid actor, long expectedVersion, Guid invitee, Guid invitationId,
        Guid eventId, DateTimeOffset utcNow, DateTimeOffset expiresBefore, SocialFriendPair? lockedPair,
        bool invitationEligibilityApproved)
    {
        if (!CanChange(expectedVersion, eventId, utcNow) || !Leader(actor) || invitee == Guid.Empty ||
            invitationId == Guid.Empty || !Utc(expiresBefore) || expiresBefore <= utcNow ||
            Members.ContainsKey(invitee) || !invitationEligibilityApproved ||
            !PairPermits(actor, invitee, lockedPair) ||
            Invitations.Values.Any(i => i.InvitationId == invitationId) ||
            (Invitations.TryGetValue(invitee, out var old) && old.ExpiresBefore > utcNow))
            return null;
        var invites = CopyInvites();
        invites[invitee] = new(invitationId, invitee, actor, expiresBefore);
        return Next(SocialClubAction.Invite, actor, invitee, invitationId, eventId, utcNow,
            CopyMembers(), invites);
    }

    internal SocialClubChange? Answer(Guid authorizedActor, long expectedVersion, Guid invitationId,
        bool accept, Guid eventId, DateTimeOffset utcNow, SocialFriendPair? lockedPair,
        bool membershipEligibilityApproved)
    {
        if (!CanChange(expectedVersion, eventId, utcNow) ||
            !Invitations.TryGetValue(authorizedActor, out var invite) || invite.InvitationId != invitationId ||
            (accept && (utcNow >= invite.ExpiresBefore || !Leader(invite.IssuedBy) ||
                !PairPermits(invite.IssuedBy, authorizedActor, lockedPair) || !membershipEligibilityApproved)))
            return null;
        var members = CopyMembers();
        var invites = CopyInvites();
        invites.Remove(authorizedActor);
        // Acceptance is explicit, not an automatic membership inferred from invitation.
        if (accept && !members.TryAdd(authorizedActor, new(authorizedActor, SocialClubRole.Member, utcNow)))
            return null;
        return Next(accept ? SocialClubAction.Accept : SocialClubAction.Decline,
            authorizedActor, authorizedActor, invitationId, eventId, utcNow, members, invites);
    }

    internal SocialClubChange? RevokeInvite(Guid actor, long expectedVersion, Guid invitee, Guid invitationId,
        Guid eventId, DateTimeOffset utcNow)
    {
        if (!CanChange(expectedVersion, eventId, utcNow) || !Leader(actor) ||
            !Invitations.TryGetValue(invitee, out var invite) || invite.InvitationId != invitationId)
            return null;
        var invites = CopyInvites();
        invites.Remove(invitee);
        return Next(SocialClubAction.RevokeInvite, actor, invitee, invitationId, eventId,
            utcNow, CopyMembers(), invites);
    }

    internal SocialClubChange? TransferLeadership(Guid leader, long expectedVersion, Guid nextLeader,
        Guid eventId, DateTimeOffset utcNow)
    {
        if (!CanChange(expectedVersion, eventId, utcNow) || !Leader(leader) ||
            !Members.TryGetValue(nextLeader, out var recipient) || recipient.Role != SocialClubRole.Member)
            return null;
        var members = CopyMembers();
        members[leader] = members[leader] with { Role = SocialClubRole.Member };
        members[nextLeader] = recipient with { Role = SocialClubRole.Leader };
        // No outstanding invitation survives a leadership change.
        return Next(SocialClubAction.Transfer, leader, nextLeader, null, eventId, utcNow, members, new());
    }

    internal SocialClubChange? Remove(Guid leader, long expectedVersion, Guid memberAccountId,
        Guid eventId, DateTimeOffset utcNow)
    {
        if (!CanChange(expectedVersion, eventId, utcNow) || !Leader(leader) ||
            !Members.TryGetValue(memberAccountId, out var member) || member.Role != SocialClubRole.Member)
            return null;
        var members = CopyMembers();
        members.Remove(memberAccountId);
        return Next(SocialClubAction.Remove, leader, memberAccountId, null, eventId, utcNow,
            members, CopyInvites());
    }

    internal SocialClubChange? Leave(Guid actor, long expectedVersion, Guid eventId, DateTimeOffset utcNow)
    {
        if (!CanChange(expectedVersion, eventId, utcNow) || !Members.TryGetValue(actor, out var member) ||
            (member.Role == SocialClubRole.Leader && Members.Count != 1))
            return null;
        var members = CopyMembers();
        members.Remove(actor);
        var close = members.Count == 0;
        return Next(SocialClubAction.Leave, actor, actor, null, eventId, utcNow,
            members, close ? new() : CopyInvites(), close);
    }

    private SocialClubChange Next(SocialClubAction action, Guid actor, Guid subject, Guid? invitation,
        Guid eventId, DateTimeOffset utcNow, Dictionary<Guid, SocialClubMember> members,
        Dictionary<Guid, SocialClubInvite> invites, bool closed = false)
    {
        long nextVersion = Version + 1;
        return new(new SocialClub(ClubId, Name, nextVersion, closed, utcNow, members, invites),
            new(eventId, ClubId, action, actor, subject, invitation, Version, nextVersion, utcNow));
    }

    private bool Leader(Guid actor) => Members.TryGetValue(actor, out var m) && m.Role == SocialClubRole.Leader;
    private bool CanChange(long expected, Guid eventId, DateTimeOffset utcNow) =>
        !Closed && expected == Version && Version < long.MaxValue && eventId != Guid.Empty &&
        Utc(utcNow) && utcNow >= ChangedAt;
    private static bool PairPermits(Guid first, Guid second, SocialFriendPair? lockedPair) =>
        lockedPair is not null && lockedPair.Matches(first, second) && !lockedPair.Blocked;
    internal static bool Utc(DateTimeOffset time) => time != default && time.Offset == TimeSpan.Zero;
    private static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 64 && !name.Any(char.IsControl);
    private Dictionary<Guid, SocialClubMember> CopyMembers() => Members.ToDictionary(p => p.Key, p => p.Value);
    private Dictionary<Guid, SocialClubInvite> CopyInvites() => Invitations.ToDictionary(p => p.Key, p => p.Value);
}

// Contribution is computed by the approved scoring policy and binds the player's
// frozen, audited membership at MatchStarted. The caller must independently
// establish those facts from an official final Ranked adjudication.
internal sealed record SocialClubScore(Guid ClubId, Guid AccountId, Guid MatchId, Guid ResultId,
    Guid MembershipAuditId, string SeasonId, string PolicyVersion, DateTimeOffset StartedAt,
    DateTimeOffset AdjudicatedAt, int Points);
internal enum SocialClubScoreDecision { Append, Replay, Conflict }
internal sealed record SocialClubSeasonClose(Guid ClubId, string SeasonId, Guid ClosingEventId,
    long Points, int Contributions, DateTimeOffset ClosedAt);

internal static class SocialClubSeasonScores
{
    // Read the complete committed history for (match, account) across clubs
    // and seasons. Unique storage keys cannot include the club or result ID.
    // Caller locks this key and the club-season before appending any points.
    internal static SocialClubScoreDecision Plan(SocialClubScore evidence, RankedSeasonWindow season,
        bool finalRankedAndParticipationApproved, IReadOnlyCollection<SocialClubScore>? committed,
        SocialClubSeasonClose? alreadyClosed)
    {
        if (!finalRankedAndParticipationApproved || !Valid(evidence, season) || committed is null)
            return SocialClubScoreDecision.Conflict;
        if (committed.Count != 0)
            return committed.Count == 1 && committed.Single() == evidence
                ? SocialClubScoreDecision.Replay : SocialClubScoreDecision.Conflict;
        return alreadyClosed is null ? SocialClubScoreDecision.Append : SocialClubScoreDecision.Conflict;
    }

    // Closing a quarter must be explicitly authorized after outstanding results
    // have been adjudicated. A null history is unavailable, not a zero score.
    // The same locked snapshot is used to persist a single immutable closing event.
    internal static SocialClubSeasonClose? Close(Guid clubId, RankedSeasonWindow season,
        Guid closingEventId, DateTimeOffset utcNow, bool allResultsSettled,
        IReadOnlyCollection<SocialClubScore>? committed, SocialClubSeasonClose? prior)
    {
        if (clubId == Guid.Empty || closingEventId == Guid.Empty || !Canonical(season) ||
            !SocialClub.Utc(utcNow) || utcNow < season.EndsBefore || !allResultsSettled || committed is null)
            return null;
        long points = 0;
        var keys = new HashSet<(Guid Match, Guid Account)>();
        foreach (var row in committed)
        {
            if (!Valid(row, season) || row.ClubId != clubId || row.AdjudicatedAt > (prior?.ClosedAt ?? utcNow) ||
                !keys.Add((row.MatchId, row.AccountId)) || points > long.MaxValue - row.Points)
                return null;
            points += row.Points;
        }

        if (prior is not null)
            return prior.ClubId == clubId && prior.SeasonId == season.Id &&
                prior.ClosingEventId == closingEventId && SocialClub.Utc(prior.ClosedAt) &&
                prior.ClosedAt >= season.EndsBefore && prior.ClosedAt <= utcNow &&
                prior.Points == points && prior.Contributions == keys.Count ? prior : null;
        return new(clubId, season.Id, closingEventId, points, keys.Count, utcNow);
    }

    internal static bool Canonical(RankedSeasonWindow season)
    {
        if (!SocialClub.Utc(season.StartsAt) || !SocialClub.Utc(season.EndsBefore)) return false;
        try { return season == RankedSeasonPolicy.WindowContaining(season.StartsAt); }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    private static bool Valid(SocialClubScore? row, RankedSeasonWindow season) =>
        row is not null && Canonical(season) && row.SeasonId == season.Id &&
        row.ClubId != Guid.Empty && row.AccountId != Guid.Empty && row.MatchId != Guid.Empty &&
        row.ResultId != Guid.Empty && row.MembershipAuditId != Guid.Empty && row.Points > 0 &&
        !string.IsNullOrWhiteSpace(row.PolicyVersion) && SocialClub.Utc(row.StartedAt) &&
        SocialClub.Utc(row.AdjudicatedAt) && row.StartedAt.Ticks % 10 == 0 &&
        row.AdjudicatedAt.Ticks % 10 == 0 && row.StartedAt >= season.StartsAt &&
        row.StartedAt < season.EndsBefore && row.AdjudicatedAt > row.StartedAt;
}
