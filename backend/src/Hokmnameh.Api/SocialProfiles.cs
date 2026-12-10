namespace Hokmnameh.Api;

internal enum SocialVisibility { Private = 0, FriendsOnly = 1, Public = 2 }
internal enum SocialRegionDisclosure { None = 0, Country = 1, Province = 2, City = 3 }

internal sealed record SocialPrivacy(Guid AccountId, SocialVisibility Visibility,
    bool AllowFriendRequests, bool AllowLeaderboard, SocialRegionDisclosure RegionDisclosure, long Version);

// Explicit opt-in; a missing settings row is never interpreted as Public.
internal static class SocialPrivacyPlanning
{
    internal static SocialPrivacy Initial(Guid accountId)
    {
        if (accountId == Guid.Empty) throw new ArgumentException("Account required.", nameof(accountId));
        return new(accountId, SocialVisibility.Private, false, false, SocialRegionDisclosure.None, 1);
    }

    internal static SocialPrivacy? Change(Guid authorizedAccount, SocialPrivacy lockedCurrent, long expectedVersion,
        SocialVisibility visibility, bool allowRequests, bool allowLeaderboard, SocialRegionDisclosure disclosure)
    {
        if (!Valid(lockedCurrent) || authorizedAccount != lockedCurrent.AccountId ||
            expectedVersion != lockedCurrent.Version ||
            !Enum.IsDefined(visibility) || !Enum.IsDefined(disclosure) ||
            (allowLeaderboard && visibility != SocialVisibility.Public))
            return null;
        if (visibility == lockedCurrent.Visibility && allowRequests == lockedCurrent.AllowFriendRequests &&
            allowLeaderboard == lockedCurrent.AllowLeaderboard && disclosure == lockedCurrent.RegionDisclosure)
            return lockedCurrent;
        if (expectedVersion == long.MaxValue) return null;
        return new(authorizedAccount, visibility, allowRequests, allowLeaderboard, disclosure, expectedVersion + 1);
    }

    internal static bool Valid(SocialPrivacy? settings) =>
        settings is not null && settings.AccountId != Guid.Empty && settings.Version > 0 &&
        Enum.IsDefined(settings.Visibility) && Enum.IsDefined(settings.RegionDisclosure) &&
        (!settings.AllowLeaderboard || settings.Visibility == SocialVisibility.Public);
}

internal enum SocialConnection { None = 0, Pending = 1, Friends = 2 }
internal enum SocialFriendAction { Request = 0, Accept = 1, Decline = 2, Cancel = 3, Remove = 4, Block = 5, Unblock = 6 }
internal enum SocialFriendStatus { Proposed, Unchanged, Unavailable, StaleVersion, Conflict }
internal readonly record struct SocialFriendChange(SocialFriendStatus Status, SocialFriendPair? Pair = null);

// A canonical pair, including two independent directional blocks. The storage
// adapter must lock both account privacy rows and the unordered pair, check
// the expected version, and commit the transition plus its audit receipt.
internal sealed class SocialFriendPair
{
    internal Guid First { get; }
    internal Guid Second { get; }
    internal SocialConnection Connection { get; }
    internal Guid? RequestedBy { get; }
    internal bool FirstBlocks { get; }
    internal bool SecondBlocks { get; }
    internal long Version { get; }
    internal DateTimeOffset ChangedAt { get; }
    internal bool Blocked => FirstBlocks || SecondBlocks;

    private SocialFriendPair(Guid first, Guid second, SocialConnection connection, Guid? requestedBy,
        bool firstBlocks, bool secondBlocks, long version, DateTimeOffset changedAt)
    {
        First = first; Second = second; Connection = connection; RequestedBy = requestedBy;
        FirstBlocks = firstBlocks; SecondBlocks = secondBlocks; Version = version; ChangedAt = changedAt;
    }

    // Called only after confirming that no committed row exists for the pair.
    internal static SocialFriendPair Empty(Guid account, Guid other)
    {
        if (account == Guid.Empty || other == Guid.Empty || account == other)
            throw new ArgumentException("Two distinct accounts are required.");
        return account.CompareTo(other) < 0
            ? new(account, other, SocialConnection.None, null, false, false, 0, default)
            : new(other, account, SocialConnection.None, null, false, false, 0, default);
    }

    internal static SocialFriendPair? FromCommitted(Guid first, Guid second, SocialConnection connection,
        Guid? requestedBy, bool firstBlocks, bool secondBlocks, long version, DateTimeOffset changedAt)
    {
        if (first == Guid.Empty || second == Guid.Empty || first.CompareTo(second) >= 0 ||
            version <= 0 || changedAt == default || changedAt.Offset != TimeSpan.Zero ||
            !Enum.IsDefined(connection) ||
            ((firstBlocks || secondBlocks) && connection != SocialConnection.None) ||
            (connection == SocialConnection.Pending
                ? requestedBy != first && requestedBy != second
                : requestedBy is not null))
            return null;
        return new(first, second, connection, requestedBy, firstBlocks, secondBlocks, version, changedAt);
    }

    internal bool Matches(Guid account, Guid other) =>
        (account == First && other == Second) || (account == Second && other == First);

    // The target settings must be read under the same transaction for a request.
    // The outward response to missing/blocked/nonconsenting targets should be
    // identical; internal status must not be serialized to reveal who blocked.
    internal SocialFriendChange Apply(Guid authorizedActor, Guid other, long expectedVersion,
        SocialFriendAction action, DateTimeOffset utcNow, SocialPrivacy? lockedTargetPrivacy = null)
    {
        if (!Matches(authorizedActor, other) || utcNow == default ||
            utcNow.Offset != TimeSpan.Zero || utcNow < ChangedAt || !Enum.IsDefined(action))
            return new(SocialFriendStatus.Conflict);
        if (expectedVersion != Version) return new(SocialFriendStatus.StaleVersion);
        bool actorIsFirst = authorizedActor == First;
        bool actorBlocks = actorIsFirst ? FirstBlocks : SecondBlocks;

        if (action is SocialFriendAction.Block or SocialFriendAction.Unblock)
        {
            bool block = action == SocialFriendAction.Block;
            if (actorBlocks == block) return new(SocialFriendStatus.Unchanged, this);
            // A block immediately clears the pending/accepted connection. An
            // unblock can never revive old consent or clear the other block.
            return Next(SocialConnection.None, null,
                actorIsFirst ? block : FirstBlocks, actorIsFirst ? SecondBlocks : block, utcNow);
        }
        if (Blocked) return new(SocialFriendStatus.Unavailable);

        switch (action)
        {
            case SocialFriendAction.Request:
                if (Connection == SocialConnection.Pending && RequestedBy == authorizedActor)
                    return new(SocialFriendStatus.Unchanged, this);
                if (Connection != SocialConnection.None || !SocialPrivacyPlanning.Valid(lockedTargetPrivacy) ||
                    lockedTargetPrivacy!.AccountId != other || !lockedTargetPrivacy.AllowFriendRequests)
                    return new(SocialFriendStatus.Unavailable);
                return Next(SocialConnection.Pending, authorizedActor, false, false, utcNow);
            case SocialFriendAction.Accept:
            case SocialFriendAction.Decline:
                if (Connection != SocialConnection.Pending || RequestedBy != other)
                    return new(SocialFriendStatus.Unavailable);
                return Next(action == SocialFriendAction.Accept ? SocialConnection.Friends : SocialConnection.None,
                    null, false, false, utcNow);
            case SocialFriendAction.Cancel:
                if (Connection != SocialConnection.Pending || RequestedBy != authorizedActor)
                    return new(SocialFriendStatus.Unavailable);
                return Next(SocialConnection.None, null, false, false, utcNow);
            case SocialFriendAction.Remove:
                if (Connection != SocialConnection.Friends) return new(SocialFriendStatus.Unavailable);
                return Next(SocialConnection.None, null, false, false, utcNow);
            default:
                return new(SocialFriendStatus.Conflict);
        }
    }

    private SocialFriendChange Next(SocialConnection connection, Guid? requester,
        bool firstBlocks, bool secondBlocks, DateTimeOffset utcNow) =>
        Version == long.MaxValue ? new(SocialFriendStatus.Conflict) :
            new(SocialFriendStatus.Proposed,
                new SocialFriendPair(First, Second, connection, requester, firstBlocks, secondBlocks,
                    Version + 1, utcNow));
}

// Region identifiers are canonical directory codes chosen with consent, never
// inferred from IP/device/GPS. The adapter must verify membership and ancestry
// against the approved directory before constructing this snapshot.
internal sealed record SocialRegionPath(string Country, string? Province, string? City)
{
    internal static bool Valid(SocialRegionPath region) =>
        Code(region.Country) && (region.Province is null || Code(region.Province)) &&
        (region.City is null || (region.Province is not null && Code(region.City)));

    internal static bool Code(string? value) => value is { Length: >= 1 and <= 48 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal SocialRegionPath? Limit(SocialRegionDisclosure disclosure) => disclosure switch
    {
        SocialRegionDisclosure.Country => new(Country, null, null),
        SocialRegionDisclosure.Province => new(Country, Province, null),
        SocialRegionDisclosure.City => this,
        _ => null
    };
}

// PublicProfileId is a random, server-managed social alias, distinct from the
// private account ID. Never populate these display fields from phone, email,
// inventory, precise location, MMR, behavior history or identity credentials.
internal sealed record SocialProfileSnapshot(SocialPrivacy Privacy, Guid PublicProfileId,
    string Nickname, string AvatarId, SocialRegionPath? ConsentedRegion);
internal sealed record SocialPublicProfile(Guid PublicProfileId, string Nickname, string AvatarId,
    SocialRegionPath? Region);

internal static class SocialProfileProjection
{
    // A missing pair means a missing authorization read rather than a confirmed
    // empty pair. Blocks override all non-self visibility, including Public.
    internal static SocialPublicProfile? ForViewer(Guid authorizedViewer, SocialProfileSnapshot profile,
        SocialFriendPair? lockedPair)
    {
        if (authorizedViewer == Guid.Empty || !Valid(profile)) return null;
        var account = profile.Privacy.AccountId;
        if (account != authorizedViewer &&
            (lockedPair is null || !lockedPair.Matches(authorizedViewer, account) || lockedPair.Blocked ||
             (profile.Privacy.Visibility != SocialVisibility.Public &&
              (profile.Privacy.Visibility != SocialVisibility.FriendsOnly ||
               lockedPair.Connection != SocialConnection.Friends))))
            return null;
        return new(profile.PublicProfileId, profile.Nickname, profile.AvatarId,
            profile.ConsentedRegion?.Limit(profile.Privacy.RegionDisclosure));
    }

    internal static bool Valid(SocialProfileSnapshot? profile) =>
        profile is not null && SocialPrivacyPlanning.Valid(profile.Privacy) &&
        profile.PublicProfileId != Guid.Empty && profile.PublicProfileId != profile.Privacy.AccountId &&
        !string.IsNullOrWhiteSpace(profile.Nickname) && profile.Nickname.Length is >= 3 and <= 24 &&
        profile.Nickname.All(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '_' or '-') && SocialRegionPath.Code(profile.AvatarId) &&
        (profile.ConsentedRegion is null || SocialRegionPath.Valid(profile.ConsentedRegion));
}
