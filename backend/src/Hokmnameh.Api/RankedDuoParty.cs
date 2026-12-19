namespace Hokmnameh.Api;

// Internal commands use the authenticated server account, never an identity from request JSON.
// The future durable adapter must compare PartyVersion when writing a transition and invalidate
// its old queue binding in the same transaction. An active Ready or match is not cancelled here.
internal sealed record RankedDuoState(Guid PartyId,Guid LeaderId,Guid? PartnerId,long Version,bool Closed,
    Guid? InviteId,Guid? Invitee,DateTimeOffset? InviteExpires,DateTimeOffset UpdatedAt);

internal sealed class RankedDuoParty
{
    private sealed record Invitation(Guid Id, Guid AccountId, DateTimeOffset ExpiresAt);
    private readonly Invitation? _invitation;
    private readonly DateTimeOffset _updatedAt;

    public Guid PartyId { get; }
    public Guid LeaderId { get; }
    public Guid? PartnerId { get; }
    public long PartyVersion { get; }
    public bool Closed { get; }

    private RankedDuoParty(Guid partyId, Guid leaderId, Guid? partnerId, long partyVersion,
        bool closed, Invitation? invitation, DateTimeOffset now)
    {
        PartyId = partyId;
        LeaderId = leaderId;
        PartnerId = partnerId;
        PartyVersion = partyVersion;
        Closed = closed;
        _invitation = invitation;
        _updatedAt = now;
    }

    public static RankedDuoParty Create(Guid partyId, Guid authenticatedLeader, DateTimeOffset utcNow)
    {
        if (partyId == Guid.Empty || authenticatedLeader == Guid.Empty || utcNow == default ||
            utcNow.Offset != TimeSpan.Zero)
            throw new ArgumentException("Valid party, leader and UTC server time required.");
        return new RankedDuoParty(partyId, authenticatedLeader, null, 1, false, null, utcNow);
    }

    internal RankedDuoState Snapshot()=>new(PartyId,LeaderId,PartnerId,PartyVersion,Closed,
        _invitation?.Id,_invitation?.AccountId,_invitation?.ExpiresAt,_updatedAt);

    internal static RankedDuoParty RestoreCommitted(RankedDuoState s)
    {
        bool hasInvite=s.InviteId.HasValue&&s.Invitee.HasValue&&s.InviteExpires.HasValue;
        if(s.PartyId==Guid.Empty||s.LeaderId==Guid.Empty||s.Version<1||s.UpdatedAt==default||
            s.UpdatedAt.Offset!=TimeSpan.Zero||s.PartnerId==Guid.Empty||s.PartnerId==s.LeaderId||
            (s.InviteId.HasValue||s.Invitee.HasValue||s.InviteExpires.HasValue)!=hasInvite||
            (hasInvite&&(s.InviteId==Guid.Empty||s.Invitee==Guid.Empty||s.Invitee==s.LeaderId||
                s.PartnerId.HasValue||s.InviteExpires!.Value.Offset!=TimeSpan.Zero||s.InviteExpires.Value<=s.UpdatedAt))||
            (s.Closed&&(s.PartnerId.HasValue||hasInvite)))
            throw new ArgumentException("Invalid committed Duo state.");
        return new(s.PartyId,s.LeaderId,s.PartnerId,s.Version,s.Closed,
            hasInvite?new Invitation(s.InviteId!.Value,s.Invitee!.Value,s.InviteExpires!.Value):null,s.UpdatedAt);
    }

    // Issuing the invite records the leader's consent; accepting records the other player's.
    public RankedDuoParty Invite(Guid actor, long expectedVersion, Guid invitee, Guid inviteId,
        DateTimeOffset utcNow, TimeSpan validFor)
    {
        Check(expectedVersion, utcNow);
        if (actor != LeaderId || invitee == LeaderId || invitee == Guid.Empty ||
            inviteId == Guid.Empty || inviteId == _invitation?.Id || PartnerId != null ||
            validFor <= TimeSpan.Zero || validFor > DateTimeOffset.MaxValue - utcNow)
            throw new InvalidOperationException("Invalid Duo invitation.");

        return Next(null, false, new Invitation(inviteId, invitee, utcNow + validFor), utcNow);
    }

    public RankedDuoParty AnswerInvite(Guid actor, long expectedVersion, Guid inviteId,
        bool accept, DateTimeOffset utcNow)
    {
        Check(expectedVersion, utcNow);
        if (_invitation is not { } pending || pending.Id != inviteId || pending.AccountId != actor ||
            utcNow >= pending.ExpiresAt || PartnerId != null)
            throw new InvalidOperationException("No valid invitation for this player.");
        return Next(accept ? actor : null, false, null, utcNow);
    }

    // A partner leaving leaves the leader alone; it never creates a Solo ticket.
    // The leader leaving closes the Party and clears any pending invitation.
    public RankedDuoParty Leave(Guid actor, long expectedVersion, DateTimeOffset utcNow)
    {
        Check(expectedVersion, utcNow);
        if (actor != LeaderId && actor != PartnerId)
            throw new InvalidOperationException("Only a current member may leave.");
        return Next(null, actor == LeaderId, null, utcNow);
    }

    public bool Matches(RankedDuoBinding binding) =>
        !Closed && PartyId == binding.PartyId && PartyVersion == binding.PartyVersion &&
        LeaderId == binding.Ticket.FirstAccountId && PartnerId is Guid partner &&
        binding.Ticket.SecondAccountId == partner;

    private RankedDuoParty Next(Guid? partner, bool closed, Invitation? invitation, DateTimeOffset now) =>
        new(PartyId, LeaderId, partner, checked(PartyVersion + 1), closed, invitation, now);

    private void Check(long expectedVersion, DateTimeOffset now)
    {
        if (Closed || expectedVersion != PartyVersion || now.Offset != TimeSpan.Zero || now < _updatedAt)
            throw new InvalidOperationException("Party closed or revision is stale.");
    }
}

internal enum RankedParticipation { None, Queued, Ready, InMatch }

internal enum RankedAdmissionResult
{
    Allowed, InvalidRoster, PartyRevisionChanged, SessionUnavailable, ReputationRejected,
    Suspended, SkillUnavailable, AlreadyParticipating
}

// Facts from identity, adjudicated skill and participation stores. No economy, VIP,
// cosmetics or advertising input belongs in the trusted admission interface.
internal sealed record RankedAdmissionSubject(Guid AccountId, bool Human, bool ActiveSession,
    bool ReputationEligible, bool Suspended, RankedSkill? Skill, RankedParticipation Participation,
    bool MixedConsent);

internal sealed record RankedDuoBinding(Guid PartyId, long PartyVersion, RankedQueueTicket Ticket);

internal static class RankedQueueAdmission
{
    public static RankedAdmissionResult TryCreateDuo(RankedDuoParty party, long expectedPartyVersion,
        Guid authenticatedLeader, RankedAdmissionSubject leader, RankedAdmissionSubject partner,
        Guid ticketId, DateTimeOffset utcNow, out RankedDuoBinding? binding)
    {
        binding = null;
        if (party.Closed || party.PartyVersion != expectedPartyVersion)
            return RankedAdmissionResult.PartyRevisionChanged;
        if (party.LeaderId != authenticatedLeader || leader.AccountId != party.LeaderId ||
            party.PartnerId is not Guid partnerId || partner.AccountId != partnerId ||
            ticketId == Guid.Empty || utcNow == default || utcNow.Offset != TimeSpan.Zero)
            return RankedAdmissionResult.InvalidRoster;
        var rejection = Check(leader);
        if (rejection != RankedAdmissionResult.Allowed) return rejection;
        rejection = Check(partner);
        if (rejection != RankedAdmissionResult.Allowed) return rejection;

        binding = new RankedDuoBinding(party.PartyId, party.PartyVersion,
            new RankedQueueTicket(ticketId, party.LeaderId, partnerId, utcNow,
                leader.MixedConsent && partner.MixedConsent));
        return RankedAdmissionResult.Allowed;
    }

    public static RankedAdmissionResult TryCreateSolo(Guid authenticatedAccount,
        RankedAdmissionSubject player, Guid ticketId, DateTimeOffset utcNow, out RankedQueueTicket? ticket)
    {
        ticket = null;
        if (authenticatedAccount != player.AccountId || ticketId == Guid.Empty ||
            utcNow == default || utcNow.Offset != TimeSpan.Zero)
            return RankedAdmissionResult.InvalidRoster;
        var rejection = Check(player);
        if (rejection != RankedAdmissionResult.Allowed) return rejection;
        ticket = new RankedQueueTicket(ticketId, player.AccountId, null, utcNow, player.MixedConsent);
        return RankedAdmissionResult.Allowed;
    }

    // This preflight rejects active claims in the supplied authoritative snapshot. It
    // cannot replace a durable uniqueness constraint or a fresh check when reserving.
    private static RankedAdmissionResult Check(RankedAdmissionSubject player)
    {
        if (player.AccountId == Guid.Empty || !player.Human) return RankedAdmissionResult.InvalidRoster;
        if (!player.ActiveSession) return RankedAdmissionResult.SessionUnavailable;
        if (player.Suspended) return RankedAdmissionResult.Suspended;
        if (!player.ReputationEligible) return RankedAdmissionResult.ReputationRejected;
        if (player.Skill is not { } skill || !RankedSkillQuality.Valid(skill))
            return RankedAdmissionResult.SkillUnavailable;
        if (player.Participation != RankedParticipation.None) return RankedAdmissionResult.AlreadyParticipating;
        return RankedAdmissionResult.Allowed;
    }
}
