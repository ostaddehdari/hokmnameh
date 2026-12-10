namespace Hokmnameh.Api;

internal sealed record RoyalFocusSelection(Guid AccountId, string CollectionId, string CollectionRevision,
    long Version, DateTimeOffset SelectedAt);
internal enum RoyalFocusStatus { Proposed, Unchanged, StaleVersion, Unavailable, Conflict }
internal readonly record struct RoyalFocusChange(RoyalFocusStatus Status, RoyalFocusSelection? Selection = null);

internal static class RoyalFocusPlanning
{
    // Null current means the authorized account has no committed selection in
    // a locked read. A missing read must not be passed as a missing selection.
    // The adapter must persist under an account/version CAS with one active row.
    internal static RoyalFocusChange Select(Guid authorizedAccount, long expectedVersion,
        string collectionId, string revision, DateTimeOffset serverTime,
        RoyalFocusSelection? current, RoyalPublishedCollections catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (authorizedAccount == Guid.Empty || expectedVersion < 0 ||
            serverTime == default || serverTime.Offset != TimeSpan.Zero ||
            string.IsNullOrWhiteSpace(collectionId) || string.IsNullOrWhiteSpace(revision) ||
            (current is not null && (!Valid(current, authorizedAccount) || current.SelectedAt > serverTime)))
            return new(RoyalFocusStatus.Conflict);

        long currentVersion = current?.Version ?? 0;
        if (expectedVersion != currentVersion) return new(RoyalFocusStatus.StaleVersion);

        if (current is not null && current.CollectionId == collectionId &&
            current.CollectionRevision == revision)
            return new(RoyalFocusStatus.Unchanged, current);
        if (catalog.ReadForNewFocus(collectionId, revision) is null)
            return new(RoyalFocusStatus.Unavailable);
        if (currentVersion == long.MaxValue)
            return new(RoyalFocusStatus.Conflict);

        return new(RoyalFocusStatus.Proposed,
            new RoyalFocusSelection(authorizedAccount, collectionId, revision, currentVersion + 1, serverTime));
    }

    // The caller supplies four distinct already-authorized ranked accounts
    // in the fixed match roster. For an original start, acquire their Focus
    // snapshots in that same transaction; an explicit null means no selection.
    // A replay reads the immutable match snapshot, never today's Focus.
    internal static IReadOnlyDictionary<Guid, RoyalFocusAtStart?>? FreezeMatch(Guid matchId,
        DateTimeOffset matchStartedAt, IReadOnlyCollection<Guid> frozenRoster,
        RoyalPublishedCollections catalog, IReadOnlyDictionary<Guid, RoyalFocusSelection?>? lockedSelections,
        IReadOnlyDictionary<Guid, RoyalFocusAtStart?>? alreadyCommitted)
    {
        ArgumentNullException.ThrowIfNull(frozenRoster);
        ArgumentNullException.ThrowIfNull(catalog);
        if (matchId == Guid.Empty || matchStartedAt == default || matchStartedAt.Offset != TimeSpan.Zero ||
            frozenRoster.Count != 4 || (alreadyCommitted is null ? lockedSelections?.Count != 4 : alreadyCommitted.Count != 4))
            return null;

        var result = new Dictionary<Guid, RoyalFocusAtStart?>(4);
        foreach (var account in frozenRoster)
        {
            if (account == Guid.Empty || result.ContainsKey(account)) return null;
            if (alreadyCommitted is not null)
            {
                if (!alreadyCommitted.TryGetValue(account, out var saved) ||
                    (saved is not null && (saved.MatchId != matchId || saved.AccountId != account ||
                    saved.FocusVersion <= 0 || saved.LockedAt.Offset != TimeSpan.Zero ||
                    saved.LockedAt != matchStartedAt ||
                    catalog.ReadExisting(saved.CollectionId, saved.CollectionRevision) is null)))
                    return null;
                result.Add(account, saved);
                continue;
            }

            if (lockedSelections is null || !lockedSelections.TryGetValue(account, out var selection)) return null;
            if (selection is not null &&
                (!Valid(selection, account) || selection.SelectedAt > matchStartedAt ||
                catalog.ReadExisting(selection.CollectionId, selection.CollectionRevision) is null))
                return null;
            result.Add(account, selection is null ? null : new RoyalFocusAtStart(matchId, account,
                selection.CollectionId, selection.CollectionRevision, selection.Version, matchStartedAt));
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<Guid, RoyalFocusAtStart?>(result);
    }

    private static bool Valid(RoyalFocusSelection current, Guid account) =>
        current.AccountId == account && current.Version > 0 && current.SelectedAt != default &&
        current.SelectedAt.Offset == TimeSpan.Zero && !string.IsNullOrWhiteSpace(current.CollectionId) &&
        !string.IsNullOrWhiteSpace(current.CollectionRevision);
}
