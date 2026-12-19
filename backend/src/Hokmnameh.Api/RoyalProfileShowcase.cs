namespace Hokmnameh.Api;

// Only selected completed collection artwork is projected. Piece IDs, dates,
// claims, inventory, grant/appeal facts and review evidence never enter a view.
internal sealed class RoyalShowcaseSettings
{
    internal const int MaximumItems = 12; // bounded internal candidate; product UI cap remains reviewable
    internal Guid AccountId { get; }
    internal long Version { get; }
    internal long? ConsentProfileVersion { get; }
    internal bool Enabled => ConsentProfileVersion.HasValue;
    internal IReadOnlyList<RoyalContentRevision> Selected { get; }

    private RoyalShowcaseSettings(Guid account, long version, long? profileVersion,
        IEnumerable<RoyalContentRevision> selected)
    {
        AccountId = account; Version = version; ConsentProfileVersion = profileVersion;
        Selected = Array.AsReadOnly(selected.ToArray());
    }

    // Missing storage row is version zero, disabled; no migration opts anyone in.
    internal static RoyalShowcaseSettings Empty(Guid account) =>
        account != Guid.Empty ? new(account, 0, null, Array.Empty<RoyalContentRevision>()) :
            throw new ArgumentException("Account required.", nameof(account));

    internal static RoyalShowcaseSettings? FromCommitted(Guid account, long version, long? profileVersion,
        IReadOnlyCollection<RoyalContentRevision>? selected) =>
        account != Guid.Empty && version > 0 && selected is not null &&
        (profileVersion.HasValue ? profileVersion > 0 && ValidSelection(selected) && version < long.MaxValue : selected.Count == 0)
            ? new(account, version, profileVersion, selected) : null;

    // An enable or replacement requires both exact settings and current social
    // consent versions. Changing base profile privacy invalidates this opt-in;
    // restoring Public later is not implicit permission to show old artwork.
    internal RoyalShowcaseSettings? Replace(Guid actor, long expectedShowcaseVersion,
        long expectedProfileVersion, SocialPrivacy currentPrivacy,
        IReadOnlyCollection<RoyalContentRevision> selected)
    {
        if (actor != AccountId || expectedShowcaseVersion != Version || Version >= long.MaxValue - 1 ||
            !SocialPrivacyPlanning.Valid(currentPrivacy) || currentPrivacy.AccountId != actor ||
            currentPrivacy.Version != expectedProfileVersion || currentPrivacy.Visibility == SocialVisibility.Private ||
            !ValidSelection(selected)) return null;
        return new(actor, Version + 1, currentPrivacy.Version, selected);
    }

    // Deliberately no reason and no stale-client precondition for revocation.
    // A hide advances the version even if previously hidden, thereby fencing
    // delayed enable requests. The terminal version is reserved for hiding.
    internal static RoyalShowcaseSettings Revoked(Guid actor, long currentVersion)
    {
        if (actor == Guid.Empty || currentVersion < 0)
            throw new ArgumentException("Account and valid showcase version required.");
        long nextVersion = currentVersion == long.MaxValue ? currentVersion : currentVersion + 1;
        return new(actor, nextVersion, null, Array.Empty<RoyalContentRevision>());
    }

    internal static bool ValidSelection(IReadOnlyCollection<RoyalContentRevision>? selected) =>
        selected is { Count: >= 1 and <= MaximumItems } &&
        selected.All(RoyalStoryRegistryStore.Bounded) &&
        selected.Distinct().Count() == selected.Count;

    internal bool VisibleTo(Guid viewer, SocialPrivacy privacy, SocialFriendPair? pair) =>
        viewer != Guid.Empty && Enabled && SocialPrivacyPlanning.Valid(privacy) &&
        privacy.AccountId == AccountId && privacy.Version == ConsentProfileVersion &&
        privacy.Visibility != SocialVisibility.Private &&
        (viewer == AccountId || pair is not null && pair.Matches(viewer, AccountId) && !pair.Blocked &&
            (privacy.Visibility == SocialVisibility.Public || pair.Connection == SocialConnection.Friends));
}

internal enum RoyalShowcaseContentKind { Fiction = 1, ReviewedHistorical = 2 }
internal sealed record RoyalShowcaseArtwork(string Title, string ArtworkKey, RoyalShowcaseContentKind Kind, string ClassificationLabel);
internal sealed record RoyalPublicShowcase(Guid PublicProfileId, IReadOnlyList<RoyalShowcaseArtwork> Artwork);

// Historical display is a different publication lane, not a mutable property
// of a fictional character. A character's HistoricalReference is inspiration,
// and can NEVER convert that character/story to a historical statement.
internal sealed record RoyalReviewedHistoricalDisplay(RoyalContentRevision Key,
    RoyalLocalizedText Title, RoyalStoryAsset Artwork, Guid ReviewDecisionId, DateTimeOffset ReviewedAt);

internal static class RoyalShowcaseContent
{
    internal static RoyalShowcaseArtwork? Fiction(RoyalStoryRegistry registry, RoyalContentRevision storyKey, bool persian)
    {
        var story = registry.ReadStory(storyKey);
        if (story is null || registry.ReadCharacter(story.Character) is not { } character ||
            registry.ReadArtwork(story.Artwork) is not { } artwork ||
            string.IsNullOrWhiteSpace(story.FictionLabel.Persian) || string.IsNullOrWhiteSpace(story.FictionLabel.English) ||
            string.IsNullOrWhiteSpace(character.FictionLabel.Persian) || string.IsNullOrWhiteSpace(character.FictionLabel.English))
            return null;
        return Present(story.Title, artwork.AssetKey, RoyalShowcaseContentKind.Fiction, persian);
    }

    // A separate future authorized historical publication reader is required.
    // There is no historical catalog/approval adapter wired in this release.
    // Reject any key already used by the fictional story registry rather than
    // offering a reclassification path or trusting an artwork's appearance.
    internal static RoyalShowcaseArtwork? Historical(RoyalStoryRegistry registry,
        RoyalContentRevision expected, RoyalReviewedHistoricalDisplay? committedReview,
        DateTimeOffset now, bool persian)
    {
        if (committedReview is null || committedReview.Key != expected || !RoyalStoryRegistryStore.Bounded(expected) ||
            registry.ReadStory(expected) is not null || registry.ReadCharacter(expected) is not null ||
            registry.ReadArtwork(expected) is not null || committedReview.ReviewDecisionId == Guid.Empty ||
            committedReview.ReviewedAt == default || committedReview.ReviewedAt.Offset != TimeSpan.Zero ||
            now == default || now.Offset != TimeSpan.Zero || committedReview.ReviewedAt > now ||
            committedReview.Artwork is null || !RoyalStoryRegistryStore.Bounded(committedReview.Artwork.Key) ||
            registry.ReadArtwork(committedReview.Artwork.Key) is not null ||
            registry.ReadCharacter(committedReview.Artwork.Key) is not null ||
            registry.ReadStory(committedReview.Artwork.Key) is not null || committedReview.Artwork.Key == expected)
            return null;
        return Present(committedReview.Title, committedReview.Artwork.AssetKey, RoyalShowcaseContentKind.ReviewedHistorical, persian);
    }

    private static RoyalShowcaseArtwork? Present(RoyalLocalizedText? title, string key,
        RoyalShowcaseContentKind kind, bool persian)
    {
        if (title is null || !ValidTitle(title.Persian) || !ValidTitle(title.English) ||
            string.IsNullOrWhiteSpace(key) || key.Length > 128 ||
            key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')) return null;
        // Fixed bilingual badges, never client-supplied text or a guess based on a name.
        return new(persian ? title.Persian : title.English, key, kind,
            kind == RoyalShowcaseContentKind.Fiction ? (persian ? "افسانه‌ای" : "Fiction") :
                (persian ? "محتوای تاریخیِ بررسی‌شده" : "Reviewed historical content"));
    }

    private static bool ValidTitle(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 160 && !value.Any(char.IsControl);
}

// P3 is design evaluation only: this returns review criteria, NOT a public
// view, club inventory, shared ownership or enable command. No approval exists
// or can be manufactured by setting candidate properties on the client.
internal sealed record RoyalClubShowcaseDesignCandidate(bool IndividualSelection, bool Revocable,
    bool MembershipScoped, bool BlocksRespected, bool NoSensitiveHistory,
    bool ReadOnly, bool NoOwnershipTransfer, bool NoRankEffect, bool NoEconomicEffect,
    bool NoProgressPooling);
internal enum RoyalClubShowcaseEvaluation { RejectUnsafeDesign, IndependentApprovalRequired }
internal static class RoyalClubShowcaseDesignReview
{
    internal static RoyalClubShowcaseEvaluation Evaluate(RoyalClubShowcaseDesignCandidate? design) =>
        design is { IndividualSelection: true, Revocable: true, MembershipScoped: true,
            BlocksRespected: true, NoSensitiveHistory: true, ReadOnly: true, NoOwnershipTransfer: true,
            NoRankEffect: true, NoEconomicEffect: true, NoProgressPooling: true }
            ? RoyalClubShowcaseEvaluation.IndependentApprovalRequired
            : RoyalClubShowcaseEvaluation.RejectUnsafeDesign;
}
