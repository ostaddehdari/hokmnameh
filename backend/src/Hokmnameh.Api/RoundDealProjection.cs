using System.Security.Cryptography;
using System.Text;
using Hokmnameh.Core;

namespace Hokmnameh.Api;

// Count-only projection, with no reference to the authority's state or a
// private snapshot. This is an internal contract, not a live wire message.
internal sealed class PublicRoundDealV1
{
    public RoundEventEnvelopeV1 Metadata { get; }
    public int DealCursor { get; }
    public int PacketCardsPerSeat { get; }
    public int TotalCardsPerSeat { get; }
    internal int Stage { get; }

    private PublicRoundDealV1(RoundEventEnvelopeV1 metadata, int stage)
    {
        Metadata = metadata;
        Stage = stage;
        DealCursor = E04DealPlan.Cursor(stage);
        PacketCardsPerSeat = E04DealPlan.PacketSize(stage);
        TotalCardsPerSeat = DealCursor / 4;
    }

    public static PublicRoundDealV1 FromCommittedMetadata(RoundEventEnvelopeV1 metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.Visibility != RoundEventVisibilityV1.Public || metadata.RecipientSeat is not null)
            throw new GameRuleException("Expected a public deal event");
        int stage = metadata.Kind switch
        {
            RoundEventKindV1.DealInitial => 0,
            RoundEventKindV1.DealSecond => 1,
            RoundEventKindV1.DealFinal => 2,
            _ => throw new GameRuleException("Expected a committed deal packet")
        };
        return new(metadata, stage);
    }
}

// A disjoint payload type for exactly one authenticated seat. It neither
// retains a whole snapshot nor permits a cast/conversion to the public type.
internal sealed class SeatPrivateRoundDealV1
{
    public RoundEventEnvelopeV1 Metadata { get; }
    public Guid PublicEventId { get; }
    public int DealCursor { get; }
    public IReadOnlyList<int> Cards { get; }

    private SeatPrivateRoundDealV1(RoundEventEnvelopeV1 metadata, Guid publicEventId, int cursor, int[] cards)
    {
        Metadata = metadata;
        PublicEventId = publicEventId;
        DealCursor = cursor;
        Cards = Array.AsReadOnly(cards);
    }

    // Called only inside the authority lock with membership resolved from the
    // authenticated session. Match and seat must never originate from a
    // client command. The supplied snapshot must be authority-signed at the
    // exact committed deal cursor, before any later action or play.
    public static SeatPrivateRoundDealV1 FromAuthorizedSeatSnapshot(PublicRoundDealV1 deal,
        Guid authenticatedMatchId, int authenticatedSeat, SignedSeatSnapshotV1 signed, MatchAudit audit)
    {
        ArgumentNullException.ThrowIfNull(deal);
        ArgumentNullException.ThrowIfNull(signed);
        ArgumentNullException.ThrowIfNull(audit);
        var parent = deal.Metadata;
        var view = signed.Snapshot;
        if (authenticatedMatchId == Guid.Empty || parent.MatchId != authenticatedMatchId ||
            authenticatedSeat is < 0 or > 3 || signed.RoomId != authenticatedMatchId ||
            signed.Seat != authenticatedSeat || signed.StateVersion != parent.StateVersion ||
            view is null || view.yourSeat != authenticatedSeat || view.round != parent.RoundId ||
            view.ruleset != parent.RulesetVersion || view.dealPlanVersion != E04DealPlan.Version ||
            view.dealCursor != deal.DealCursor || audit.StateVersion != parent.StateVersion ||
            signed.Signature is not { Length: 64 })
            throw new GameRuleException("Private deal context mismatch");

        // Confirm the public metadata still identifies this audit's last
        // committed event; do not accept an invented cursor or action ID.
        var committed = audit.Events[audit.Events.Count - 1];
        string expectedKind = deal.Stage switch { 0 => "deal-initial", 1 => "deal-second", _ => "deal-final" };
        if (committed.ActionId != parent.EventId || committed.Sequence != parent.Sequence ||
            committed.StateVersion != parent.StateVersion || committed.Timestamp != parent.Timestamp ||
            committed.RulesetVersion != parent.RulesetVersion || committed.Kind != expectedKind ||
            committed.ActorSeat != -1 || committed.PublicValue != deal.DealCursor)
            throw new GameRuleException("Private deal requires a committed packet");

        if (!audit.Verify(signed))
            throw new GameRuleException("Private deal snapshot proof invalid");

        // The authority preserves insertion order while dealing. All seats
        // have exactly cursor/4 cards and no play has occurred, so the final
        // packet-size cards are precisely this seat's newly dealt packet.
        var phase = deal.Stage switch
        {
            0 => GamePhase.ChoosingTrump,
            1 => GamePhase.DealingFinal,
            _ => GamePhase.Playing
        };
        if (view.phase != (int)phase || view.hakem is < 0 or > 3 ||
            (deal.Stage == 0 ? view.trump != -1 : view.trump is < 0 or > 3) ||
            view.hand is null || view.hand.Length != deal.TotalCardsPerSeat ||
            view.hand.Any(card => card is < 0 or > 51) || view.hand.Distinct().Count() != view.hand.Length ||
            view.handCounts is not { Length: 4 } || view.handCounts.Any(count => count != deal.TotalCardsPerSeat) ||
            view.trick is not { Length: 0 } || view.lastTrick is not { Length: 0 } ||
            view.tricksWon is not { Length: 2 } || view.tricksWon.Any(count => count != 0))
            throw new GameRuleException("Private deal snapshot not at packet boundary");

        // Derive a stable, seat-specific delivery identifier from public
        // metadata only. A retry cannot invent another delivery ID. It is
        // not a credential; persistence and uniqueness enforcement belong
        // to the future transport/idempotency layer.
        var bytes = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"hokmnameh-private-deal-v1\0{parent.MatchId:N}:{parent.RoundId}:{parent.EventId:N}:{parent.Sequence}:{authenticatedSeat}"));
        var privateId = new Guid(SHA256.HashData(bytes).AsSpan(0, 16));
        if (privateId == Guid.Empty || audit.ContainsAction(privateId))
            throw new GameRuleException("Private deal delivery identity conflict");
        var metadata = parent.CreatePrivateDealMetadata(privateId, authenticatedSeat);
        int[] packet = view.hand[^deal.PacketCardsPerSeat..];
        return new(metadata, parent.EventId, deal.DealCursor, packet);
    }
}
