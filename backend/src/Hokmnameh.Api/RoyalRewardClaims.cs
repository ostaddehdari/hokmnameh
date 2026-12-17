namespace Hokmnameh.Api;

// All identifiers are internal, immutable authority receipts. None is an HTTP
// grant command. The collection revision is part of the canonical entitlement
// and grant key, independent of the request made by a particular device.
internal readonly record struct RoyalRewardKey(Guid AccountId, string CollectionId, string CollectionRevision);
internal enum RoyalCosmeticKind { Avatar = 1, CardBack, Table, Frame, Emote, Title, Badge }
internal sealed record RoyalCosmeticDefinition(RoyalContentRevision Reference, RoyalCosmeticKind Kind, string AssetKey)
{
    internal bool Valid => !string.IsNullOrWhiteSpace(Reference.Id) &&
        !string.IsNullOrWhiteSpace(Reference.Revision) && Enum.IsDefined(Kind) &&
        !string.IsNullOrWhiteSpace(AssetKey);
}

internal sealed record RoyalCompletion(RoyalRewardKey Key, DateTimeOffset CompletedAt);
internal sealed record RoyalEntitlement(RoyalRewardKey Key, RoyalCosmeticDefinition Cosmetic, DateTimeOffset EntitledAt);
internal sealed record RoyalClaim(RoyalRewardKey Key, Guid FirstRequestId, DateTimeOffset RequestedAt);
internal sealed record RoyalClaimRequest(Guid AccountId, Guid RequestId, RoyalRewardKey Key, DateTimeOffset RecordedAt);
internal sealed record RoyalGrantOutbox(RoyalRewardKey GrantKey, RoyalCosmeticDefinition Cosmetic, DateTimeOffset EnqueuedAt);
internal sealed record RoyalInventoryItem(Guid AccountId, RoyalCosmeticDefinition Cosmetic, DateTimeOffset GrantedAt);
internal sealed record RoyalGrantSettlement(RoyalRewardKey GrantKey, RoyalCosmeticDefinition Cosmetic, DateTimeOffset SettledAt);

// Null rows here mean the trusted transaction actually read and found no rows.
// The caller keeps a lock on the entire account and collection revision through
// the read, plan and commit, including authoritative effective ownership and
// moderation/correction holds. Missing snapshots must fail closed.
internal sealed record RoyalRewardState(RoyalCompletion? Completion, RoyalEntitlement? Entitlement,
    RoyalClaim? Claim, RoyalGrantOutbox? Outbox, RoyalGrantSettlement? Settlement, RoyalInventoryItem? Inventory);
internal enum RoyalCompletionStatus { Incomplete, Proposed, Replay, Held, Conflict }
internal readonly record struct RoyalCompletionPlan(RoyalCompletionStatus Status,
    RoyalCompletion? Completion = null, RoyalEntitlement? Entitlement = null);
internal enum RoyalClaimStatus { Unavailable, Pending, Claimed, Conflict }
internal readonly record struct RoyalClaimPlan(RoyalClaimStatus Status, RoyalClaimRequest? RequestToInsert = null,
    RoyalClaim? ClaimToInsert = null, RoyalGrantOutbox? OutboxToInsert = null);
internal enum RoyalReconciliationStatus { Pending, Settled, AlreadySettled, Held, Conflict }
internal readonly record struct RoyalReconciliationPlan(RoyalReconciliationStatus Status,
    RoyalInventoryItem? InventoryToInsert = null, RoyalGrantSettlement? SettlementToInsert = null);

internal static class RoyalRewardClaims
{
    internal static RoyalCompletionPlan Complete(Guid accountId, RoyalPublishedCollection definition,
        RoyalCosmeticDefinition cosmetic, IReadOnlyCollection<string>? committedActivePieces,
        bool heldForReview, DateTimeOffset now, RoyalRewardState? state)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var key = Key(accountId, definition);
        if (!ValidInputs(key, definition, cosmetic, now, state) ||
            !TryOwnership(definition, committedActivePieces, out bool complete))
            return new(RoyalCompletionStatus.Conflict);
        if (heldForReview) return new(RoyalCompletionStatus.Held);
        if (state!.Completion is { } previous)
        {
            // An historical completion is not deleted when authoritative
            // compensation subsequently removes effective ownership.
            return new(RoyalCompletionStatus.Replay, previous, state.Entitlement);
        }
        if (!complete) return new(RoyalCompletionStatus.Incomplete);

        return new(RoyalCompletionStatus.Proposed, new RoyalCompletion(key, now),
            new RoyalEntitlement(key, cosmetic, now));
    }

    internal static RoyalClaimPlan Request(Guid authenticatedAccount, RoyalPublishedCollection definition,
        RoyalCosmeticDefinition cosmetic, Guid requestId, IReadOnlyCollection<string>? committedActivePieces,
        bool heldForReview, DateTimeOffset now, RoyalRewardState? state, RoyalClaimRequest? existingForRequest)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var key = Key(authenticatedAccount, definition);
        if (requestId == Guid.Empty || !ValidInputs(key, definition, cosmetic, now, state) ||
            !TryOwnership(definition, committedActivePieces, out bool complete))
            return new(RoyalClaimStatus.Conflict);
        var current = state!;

        // All request-key bindings for this account must be read before
        // planning. Reusing the same idempotency key for another grant fails.
        if (existingForRequest is { } previous &&
            (previous.AccountId != authenticatedAccount || previous.RequestId != requestId ||
            previous.Key != key || current.Claim is null || !Utc(previous.RecordedAt) ||
            previous.RecordedAt < current.Claim.RequestedAt || previous.RecordedAt > now ||
            (current.Claim.FirstRequestId == requestId && previous.RecordedAt != current.Claim.RequestedAt)))
            return new(RoyalClaimStatus.Conflict);

        if (current.Claim is { } original)
        {
            // First request and its binding are written atomically. A missing
            // original binding is corrupted storage, not a new request.
            if (original.FirstRequestId == requestId && existingForRequest is null)
                return new(RoyalClaimStatus.Conflict);
            var alias = existingForRequest is null
                ? new RoyalClaimRequest(authenticatedAccount, requestId, key, now) : null;
            return new(current.Settlement is null ? RoyalClaimStatus.Pending : RoyalClaimStatus.Claimed, alias);
        }

        // Completion creates entitlement, not inventory. A separate confirmed
        // claim is required, and no new claim begins while compensation/review
        // makes the collection incomplete or holds its result.
        if (current.Entitlement is null || !complete || heldForReview)
            return new(RoyalClaimStatus.Unavailable);
        return new(RoyalClaimStatus.Pending,
            new RoyalClaimRequest(authenticatedAccount, requestId, key, now),
            new RoyalClaim(key, requestId, now), new RoyalGrantOutbox(key, cosmetic, now));
    }

    // The consumer is storage-local: it uses the durable outbox record rather
    // than a device message, rechecks effective ownership, and commits the
    // inventory row and settlement atomically. A failure before commit leaves
    // the outbox pending. A preexisting exact cosmetic can satisfy another
    // collection's reward, without manufacturing another inventory item.
    internal static RoyalReconciliationPlan Reconcile(RoyalRewardKey grantKey,
        RoyalPublishedCollection definition, RoyalCosmeticDefinition cosmetic,
        IReadOnlyCollection<string>? committedActivePieces, bool heldForReview,
        DateTimeOffset now, RoyalRewardState? state)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (grantKey != Key(grantKey.AccountId, definition) ||
            !ValidInputs(grantKey, definition, cosmetic, now, state) ||
            !TryOwnership(definition, committedActivePieces, out bool complete))
            return new(RoyalReconciliationStatus.Conflict);
        if (state!.Settlement is not null) return new(RoyalReconciliationStatus.AlreadySettled);
        if (state.Claim is null) return new(RoyalReconciliationStatus.Conflict);
        if (!complete || heldForReview) return new(RoyalReconciliationStatus.Held);

        return new(RoyalReconciliationStatus.Settled,
            state.Inventory is null ? new RoyalInventoryItem(grantKey.AccountId, cosmetic, now) : null,
            new RoyalGrantSettlement(grantKey, cosmetic, now));
    }

    // Operations can report pending work without exposing accounts, rewards
    // or idempotency keys publicly. A held receipt is still pending and must
    // remain available for an authorized correction or appeal.
    internal static bool IsPending(RoyalRewardState state) =>
        state.Claim is not null && state.Outbox is not null && state.Settlement is null;

    private static RoyalRewardKey Key(Guid account, RoyalPublishedCollection definition) =>
        new(account, definition.Collection.CollectionId, definition.Collection.Revision);

    private static bool TryOwnership(RoyalPublishedCollection definition,
        IReadOnlyCollection<string>? activePieces, out bool complete)
    {
        complete = false;
        if (activePieces is null || activePieces.Any(piece => string.IsNullOrWhiteSpace(piece) ||
                !definition.Collection.ContainsPiece(piece)) ||
            activePieces.Distinct(StringComparer.Ordinal).Count() != activePieces.Count)
            return false;
        complete = definition.Collection.NextUnowned(activePieces) is null;
        return true;
    }

    private static bool ValidInputs(RoyalRewardKey key, RoyalPublishedCollection definition,
        RoyalCosmeticDefinition cosmetic, DateTimeOffset now, RoyalRewardState? state)
    {
        if (key.AccountId == Guid.Empty || !Utc(now) || state is null || cosmetic is null ||
            !cosmetic.Valid || cosmetic.Reference != definition.CosmeticReward)
            return false;

        var completion = state.Completion;
        var entitlement = state.Entitlement;
        var claim = state.Claim;
        var outbox = state.Outbox;
        var settlement = state.Settlement;
        var inventory = state.Inventory;

        if ((completion is null) != (entitlement is null) || (claim is null) != (outbox is null) ||
            (claim is not null && entitlement is null) || (settlement is not null && claim is null))
            return false;
        if (completion is not null && (completion.Key != key || !AtOrBefore(completion.CompletedAt, now) ||
            entitlement!.Key != key || entitlement.Cosmetic != cosmetic ||
            entitlement.EntitledAt != completion.CompletedAt))
            return false;
        if (claim is not null && (claim.Key != key || claim.FirstRequestId == Guid.Empty ||
            !AtOrBefore(claim.RequestedAt, now) || claim.RequestedAt < entitlement!.EntitledAt ||
            outbox!.GrantKey != key || outbox.Cosmetic != cosmetic || outbox.EnqueuedAt != claim.RequestedAt))
            return false;
        if (inventory is not null && (inventory.AccountId != key.AccountId || inventory.Cosmetic != cosmetic ||
            !AtOrBefore(inventory.GrantedAt, now)))
            return false;
        if (settlement is not null && (settlement.GrantKey != key || settlement.Cosmetic != cosmetic ||
            !AtOrBefore(settlement.SettledAt, now) || settlement.SettledAt < claim!.RequestedAt ||
            inventory is null || inventory.GrantedAt > settlement.SettledAt))
            return false;
        return true;
    }

    private static bool AtOrBefore(DateTimeOffset value, DateTimeOffset now) => Utc(value) && value <= now;
    private static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
}
