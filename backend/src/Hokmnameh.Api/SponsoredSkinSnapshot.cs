namespace Hokmnameh.Api;

// The caller supplies already-approved artwork for this match and already-resolved
// personal equipment. This contract does not choose campaigns or grant cosmetics.
internal readonly record struct ApprovedSponsoredSkin(Guid CampaignId, string SkinId);
internal readonly record struct SponsoredSeatInput(int Seat, bool IsHuman,
    bool HasPersonalSkin, ApprovedSponsoredSkin? ApprovedSkin);
internal readonly record struct SponsoredSeatPlacement(int Seat, Guid CampaignId, string SkinId);

// This input is ONLY for a trusted, separately verified render observation.
// Constructing it is not render verification; never bind it to a public client.
internal readonly record struct SponsoredVerifiedExposure(Guid MatchId, int Seat,
    Guid CampaignId, string SkinId);
internal readonly record struct SponsoredExposureReceipt(Guid MatchId, int Seat,
    Guid CampaignId, string SkinId);

internal enum SponsoredExposureDecision { Conflict, Record, AlreadyRecorded }

internal sealed class SponsoredSkinSnapshot
{
    internal const int SeatCount = 4;
    internal Guid MatchId { get; }
    internal IReadOnlyList<SponsoredSeatPlacement> Placements { get; }

    private SponsoredSkinSnapshot(Guid matchId, SponsoredSeatPlacement[] placements)
    {
        MatchId = matchId;
        Placements = Array.AsReadOnly(placements);
    }

    // One prospective sponsor placement per seat. Personal equipment always
    // wins over the sponsor candidate and consumes no sponsored inventory.
    internal static SponsoredSkinSnapshot Capture(Guid matchId, IReadOnlyList<SponsoredSeatInput> seats)
    {
        ArgumentNullException.ThrowIfNull(seats);
        if (matchId == Guid.Empty || seats.Count != SeatCount)
            throw new ArgumentException("Expected a single match with four distinct seats.");

        var slots = new SponsoredSeatPlacement?[SeatCount];
        int seen = 0;
        foreach (var seat in seats)
        {
            if (seat.Seat is < 0 or >= SeatCount || (seen & (1 << seat.Seat)) != 0)
                throw new ArgumentException("Invalid or duplicate table seat.", nameof(seats));
            seen |= 1 << seat.Seat;

            if (!seat.IsHuman || seat.HasPersonalSkin || seat.ApprovedSkin is not { } skin) continue;
            if (skin.CampaignId == Guid.Empty || !ValidSkinId(skin.SkinId))
                throw new ArgumentException("A placement requires approved campaign and skin IDs.", nameof(seats));
            slots[seat.Seat] = new SponsoredSeatPlacement(seat.Seat, skin.CampaignId, skin.SkinId);
        }

        if (seen != (1 << SeatCount) - 1)
            throw new ArgumentException("Incomplete table seats.", nameof(seats));

        // Stable seat order is independent of request enumeration and of the
        // shuffle. These are placements, never render proof or billable views.
        return new SponsoredSkinSnapshot(matchId, slots.Where(p => p.HasValue)
            .Select(p => p.GetValueOrDefault()).ToArray());
    }

    // Pure accounting decision, not a delivery counter or billable event.
    // The caller must supply every committed receipt for this match and apply
    // Record atomically with a persistent unique (MatchId, Seat)
    // key under a per-match write transaction. No persistence or billing here.
    // Any inconsistent history or observation fails closed with no new receipt.
    internal SponsoredExposureDecision CompareVerifiedExposure(SponsoredVerifiedExposure exposure,
        IReadOnlyList<SponsoredExposureReceipt> committed, out SponsoredExposureReceipt receipt)
    {
        receipt = default;
        if (committed is null || committed.Count > Placements.Count ||
            !MatchesPlacement(exposure.MatchId, exposure.Seat, exposure.CampaignId, exposure.SkinId))
            return SponsoredExposureDecision.Conflict;

        int seen = 0;
        for (int i = 0; i < committed.Count; i++)
        {
            var item = committed[i];
            if (!MatchesPlacement(item.MatchId, item.Seat, item.CampaignId, item.SkinId) ||
                (seen & (1 << item.Seat)) != 0)
                return SponsoredExposureDecision.Conflict;
            seen |= 1 << item.Seat;
        }

        // The approved placement binds the stable key to the exact skin, so
        // retrying a recorded exposure is safe and cannot create another row.
        if ((seen & (1 << exposure.Seat)) != 0)
            return SponsoredExposureDecision.AlreadyRecorded;

        receipt = new SponsoredExposureReceipt(exposure.MatchId, exposure.Seat,
            exposure.CampaignId, exposure.SkinId);
        return SponsoredExposureDecision.Record;
    }

    private bool MatchesPlacement(Guid matchId, int seat, Guid campaignId, string skinId)
    {
        if (matchId != MatchId || seat is < 0 or >= SeatCount || campaignId == Guid.Empty ||
            !ValidSkinId(skinId)) return false;

        foreach (var placement in Placements)
            if (placement.Seat == seat && placement.CampaignId == campaignId &&
                string.Equals(placement.SkinId, skinId, StringComparison.Ordinal)) return true;
        return false;
    }

    internal static bool ValidSkinId(string? value) => value is { Length: >= 1 and <= 64 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.');
}
