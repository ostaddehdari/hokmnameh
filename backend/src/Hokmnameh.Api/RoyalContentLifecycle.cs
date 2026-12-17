namespace Hokmnameh.Api;

internal enum RoyalContentStatus { Active = 1, Paused, Archived }
internal sealed record RoyalContentAvailability(RoyalContentRevision Collection, long Version,
    RoyalContentStatus Status, DateTimeOffset ChangedAt)
{
    internal bool AcceptsNewFocus => Status == RoyalContentStatus.Active;
}

internal sealed record RoyalContentAudit(Guid EvidenceId, Guid AuthorizedAdmin, RoyalContentRevision Collection,
    long FromVersion, RoyalContentStatus From, RoyalContentStatus To, string Reason, DateTimeOffset ChangedAt);
internal sealed record RoyalContentNotification(Guid EvidenceId, RoyalContentRevision Collection,
    long Version, RoyalContentStatus Status, DateTimeOffset EnqueuedAt);
internal enum RoyalContentChangeStatus { Proposed, Replay, StaleVersion, Disallowed, Conflict }
internal readonly record struct RoyalContentChangePlan(RoyalContentChangeStatus Status,
    RoyalContentAvailability? Availability = null, RoyalContentAudit? Audit = null,
    RoyalContentNotification? Notification = null);

// Internal only; the future administrator adapter must authenticate and
// authorize the actor, assign evidence IDs, and read the actual committed
// publication and lifecycle state. These transitions never edit content,
// delete pieces, clear entitlements, revoke inventory or change locked Focus.
internal static class RoyalContentLifecycle
{
    internal static RoyalContentChangePlan Change(Guid authorizedAdmin, Guid evidenceId,
        RoyalPublishedCollection definition, string reason, long expectedVersion, RoyalContentStatus target,
        DateTimeOffset now, RoyalContentAvailability? committed, RoyalContentAudit? priorForEvidence,
        RoyalContentNotification? priorNotification)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var collection = new RoyalContentRevision(definition.Collection.CollectionId, definition.Collection.Revision);
        if (authorizedAdmin == Guid.Empty || evidenceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(reason) || reason.Length > 500 || expectedVersion <= 0 ||
            !Enum.IsDefined(target) || !Utc(now) || committed is null || committed.Collection != collection ||
            committed.Version <= 0 || !Enum.IsDefined(committed.Status) || !Utc(committed.ChangedAt) ||
            committed.ChangedAt > now || (priorForEvidence is null) != (priorNotification is null))
            return new(RoyalContentChangeStatus.Conflict);

        // A replay never overwrites a newer lifecycle version. Validate both
        // audit and notification receipts committed for this evidence ID.
        if (priorForEvidence is { } previous)
        {
            var notice = priorNotification!;
            if (previous.EvidenceId != evidenceId || previous.AuthorizedAdmin != authorizedAdmin ||
                previous.Collection != collection || previous.FromVersion != expectedVersion ||
                previous.To != target || previous.Reason != reason || !ValidTransition(previous.From, previous.To) ||
                !Utc(previous.ChangedAt) || previous.ChangedAt > committed.ChangedAt ||
                expectedVersion == long.MaxValue || committed.Version <= expectedVersion ||
                notice.EvidenceId != evidenceId || notice.Collection != collection ||
                notice.Version != expectedVersion + 1 || notice.Status != target ||
                notice.EnqueuedAt != previous.ChangedAt ||
                (committed.Version == notice.Version &&
                    (committed.Status != target || committed.ChangedAt != previous.ChangedAt)))
                return new(RoyalContentChangeStatus.Conflict);
            return new(RoyalContentChangeStatus.Replay, committed);
        }

        if (expectedVersion != committed.Version) return new(RoyalContentChangeStatus.StaleVersion);
        if (expectedVersion == long.MaxValue || !ValidTransition(committed.Status, target))
            return new(RoyalContentChangeStatus.Disallowed);

        var next = new RoyalContentAvailability(collection, expectedVersion + 1, target, now);
        return new(RoyalContentChangeStatus.Proposed, next,
            new RoyalContentAudit(evidenceId, authorizedAdmin, collection, expectedVersion,
                committed.Status, target, reason, now),
            new RoyalContentNotification(evidenceId, collection, next.Version, target, now));
    }

    private static bool ValidTransition(RoyalContentStatus from, RoyalContentStatus to) =>
        (from, to) is (RoyalContentStatus.Active, RoyalContentStatus.Paused) or
            (RoyalContentStatus.Paused, RoyalContentStatus.Active) or
            (RoyalContentStatus.Active, RoyalContentStatus.Archived) or
            (RoyalContentStatus.Paused, RoyalContentStatus.Archived);

    private static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
}
