namespace Hokmnameh.Api;

// The caller supplies already-approved artwork for this match and already-resolved
// personal equipment. This contract does not choose campaigns or grant cosmetics.
internal readonly record struct ApprovedSponsoredSkin(Guid CampaignId, string SkinId);
internal readonly record struct SponsoredSeatInput(int Seat, bool IsHuman,
    bool HasPersonalSkin, ApprovedSponsoredSkin? ApprovedSkin);
internal readonly record struct SponsoredSeatPlacement(int Seat, Guid CampaignId, string SkinId);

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
            if (skin.CampaignId == Guid.Empty || string.IsNullOrWhiteSpace(skin.SkinId))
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
}
