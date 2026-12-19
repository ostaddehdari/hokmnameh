namespace Hokmnameh.Api;

// Inventory deliberately excludes table skins (S10-W02). These slots are
// in-flow, non-interrupting creative surfaces only, not a fullscreen SDK hook.
internal enum AdSlot : short { LobbyBanner = 1, TournamentBanner = 2, ResultsBanner = 3 }
internal enum AdFormat : short { Inline = 1 }
internal enum AdSurface : short
{
    Unknown = 0, Lobby = 1, TournamentDirectory = 2, CompletedResults = 3,
    Queue = 4, ReadyCheck = 5, Cut = 6, Dealing = 7, HokmSelection = 8,
    Turn = 9, TrickResolution = 10, Reconnection = 11, Practice = 12, LocalGame = 13
}
internal enum AdDeviceClass : short { AndroidPhone = 1, AndroidTablet = 2, Desktop = 3, Other = 4 }

internal readonly record struct AdCampaignKey(Guid Id, int Revision)
{
    internal bool Valid => Id != Guid.Empty && Revision > 0;
}

internal sealed record AdTargetingConsent(long Revision, bool Region, bool Level, bool Device)
{
    internal static AdTargetingConsent Private => new(0, false, false, false);
}

// Server-resolved account/session facts. Never deserialize these from a client
// request or infer them from IP, precise location, fingerprint or device ID.
// Level is read from profiles by the store only if the current consent permits it.
internal readonly record struct AdTargetingFacts(Guid AccountId, Guid SessionId,
    string? CoarseRegion, AdDeviceClass? DeviceClass);

internal sealed record AdCampaignRevision(AdCampaignKey Key, string CreativeAssetId, AdSlot Slot, AdFormat Format,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, string? RegionCode, int? MinimumLevel,
    int? MaximumLevel, AdDeviceClass? Device, int MinimumVisibleMilliseconds, int MinimumVisibleBasisPoints)
{
    internal bool IsTargeted => RegionCode is not null || MinimumLevel.HasValue || Device.HasValue;
    internal bool Valid => Key.Valid && AdInventoryPolicy.ValidAssetKey(CreativeAssetId) &&
        Enum.IsDefined(Slot) && Format == AdFormat.Inline && AdInventoryPolicy.Utc(StartsAt) &&
        AdInventoryPolicy.Utc(EndsAt) && EndsAt > StartsAt &&
        (RegionCode is null || AdInventoryPolicy.ValidRegion(RegionCode)) &&
        (MinimumLevel.HasValue == MaximumLevel.HasValue) &&
        (!MinimumLevel.HasValue || (MinimumLevel.Value > 0 && MaximumLevel!.Value >= MinimumLevel.Value)) &&
        (!Device.HasValue || Enum.IsDefined(Device.Value)) &&
        MinimumVisibleMilliseconds is >= 1000 and <= 60_000 && MinimumVisibleBasisPoints is >= 5000 and <= 10_000;

    internal bool ActiveAt(DateTimeOffset utc) => Valid && utc >= StartsAt && utc < EndsAt;

    internal bool Matches(AdTargetingConsent consent, AdTargetingFacts facts, int? serverLevel)
    {
        if (!Valid || consent.Revision < 0) return false;
        if (RegionCode is not null && (!consent.Region || !AdInventoryPolicy.ValidRegion(facts.CoarseRegion) ||
            !string.Equals(RegionCode, facts.CoarseRegion, StringComparison.Ordinal))) return false;
        if (MinimumLevel.HasValue && (!consent.Level || !serverLevel.HasValue ||
            serverLevel.Value < MinimumLevel.Value || serverLevel.Value > MaximumLevel!.Value)) return false;
        if (Device.HasValue && (!consent.Device || facts.DeviceClass != Device)) return false;
        return true;
    }
}

// Internal owner approval; the caller must be an independently authorized
// publication adapter. This is not a capability supplied by HTTP/Unity.
internal readonly record struct AdCampaignApproval(AdCampaignKey Key, Guid DecisionId, DateTimeOffset ApprovedAt)
{
    internal bool ValidFor(AdCampaignKey key, DateTimeOffset now) => Key == key && DecisionId != Guid.Empty &&
        AdInventoryPolicy.Utc(ApprovedAt) && ApprovedAt <= now;
}

// A trusted, freshly evaluated navigation/gameplay authority supplies this
// state. A client assertion that it is showing results is NOT authority.
internal readonly record struct AdSurfaceObservation(Guid AccountId, Guid SessionId, Guid? MatchId,
    AdSurface Surface, DateTimeOffset ObservedAt, bool Foreground, bool BlockingInteraction);

internal sealed record AdPlacement(Guid PlacementId, AdCampaignKey Campaign, string CreativeAssetId,
    AdSlot Slot, Guid AccountId, Guid SessionId, Guid? MatchId, long ConsentRevision,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);

// Not a public callback DTO. A separate trusted measurement adapter must
// establish continuous foreground visibility and protected-state exclusion
// for the entire interval before issuing this evidence (not just at its end).
internal readonly record struct AdVerifiedRender(Guid EvidenceId, Guid PlacementId, Guid AccountId,
    Guid SessionId, Guid? MatchId, AdCampaignKey Campaign, AdSlot Slot, string CreativeAssetId,
    AdSurface Surface, DateTimeOffset VisibleFrom, DateTimeOffset VisibleUntil, int MinimumVisibleBasisPoints,
    bool ContinuousForeground, bool SafeSurfaceThroughout);

internal enum AdPublicationStatus { Rejected, Published, AlreadyPublished, Conflict }
internal enum AdPlacementStatus { Unavailable, Issued, AlreadyIssued, AlreadyBilled, ScopeUnavailable }
internal sealed record AdPlacementResult(AdPlacementStatus Status, AdPlacement? Placement = null);
internal enum AdImpressionStatus { Rejected, Recorded, Duplicate, Conflict }
internal sealed record AdBillingCount(AdCampaignKey Campaign, AdSlot Slot, long ValidImpressions);

internal static class AdInventoryPolicy
{
    // Conservative internal bounds, not a published delivery cadence. The
    // campaign must additionally carry explicitly approved viewability policy.
    internal static readonly TimeSpan MaxObservationAge = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan PlacementLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan PostMatchEligibility = TimeSpan.FromMinutes(30);

    internal static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero &&
        value.Ticks % 10 == 0; // PostgreSQL precision, including exact idempotency replay

    internal static bool ValidAssetKey(string? key) => key is { Length: > 0 and <= 128 } &&
        key.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.');

    // Coarse country or country/province code only (not free-text address,
    // city district, coordinates or IP). Authority chooses the approved codes.
    internal static bool ValidRegion(string? value) => value is { Length: >= 2 and <= 6 } &&
        value[0] is >= 'A' and <= 'Z' && value[1] is >= 'A' and <= 'Z' &&
        (value.Length == 2 || (value.Length >= 4 && value[2] == '-' &&
            value[3..].All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9')));

    internal static bool SurfaceMatches(AdSlot slot, AdSurface surface, Guid? matchId) => slot switch
    {
        AdSlot.LobbyBanner => surface == AdSurface.Lobby && !matchId.HasValue,
        AdSlot.TournamentBanner => surface == AdSurface.TournamentDirectory && !matchId.HasValue,
        AdSlot.ResultsBanner => surface == AdSurface.CompletedResults && matchId.HasValue && matchId != Guid.Empty,
        _ => false
    };

    internal static bool CanPlace(AdCampaignRevision campaign, AdSurfaceObservation scene, DateTimeOffset now) =>
        campaign.ActiveAt(now) && scene.AccountId != Guid.Empty && scene.SessionId != Guid.Empty &&
        scene.Foreground && !scene.BlockingInteraction && Utc(scene.ObservedAt) && scene.ObservedAt <= now &&
        now - scene.ObservedAt <= MaxObservationAge && SurfaceMatches(campaign.Slot, scene.Surface, scene.MatchId);

    internal static bool ValidExposure(AdPlacement placement, AdCampaignRevision campaign,
        AdVerifiedRender render, DateTimeOffset now) =>
        campaign.ActiveAt(now) && campaign.Key == placement.Campaign && campaign.Slot == placement.Slot &&
        campaign.CreativeAssetId == placement.CreativeAssetId && render.EvidenceId != Guid.Empty &&
        render.PlacementId == placement.PlacementId && render.AccountId == placement.AccountId &&
        render.SessionId == placement.SessionId && render.MatchId == placement.MatchId &&
        render.Campaign == placement.Campaign && render.Slot == placement.Slot &&
        render.CreativeAssetId == placement.CreativeAssetId && SurfaceMatches(render.Slot, render.Surface, render.MatchId) &&
        render.ContinuousForeground && render.SafeSurfaceThroughout && Utc(render.VisibleFrom) && Utc(render.VisibleUntil) &&
        render.VisibleFrom >= placement.IssuedAt && render.VisibleUntil > render.VisibleFrom &&
        render.VisibleUntil <= now && now < placement.ExpiresAt && render.VisibleUntil <= placement.ExpiresAt &&
        (render.VisibleUntil - render.VisibleFrom).TotalMilliseconds >= campaign.MinimumVisibleMilliseconds &&
        render.MinimumVisibleBasisPoints >= campaign.MinimumVisibleBasisPoints && render.MinimumVisibleBasisPoints <= 10000;
}
