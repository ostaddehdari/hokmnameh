using Hokmnameh.Core;

namespace Hokmnameh.Api;

internal enum RoundEventVisibilityV1
{
    Public = 1, SeatPrivate = 2
}

internal enum RoundEventKindV1
{
    CutSelected = 1, CutFallback = 2, RoundStarted = 3, DealInitial = 4, DealSecond = 5, DealFinal = 6,
    TrumpSelected = 7, TrumpFallback = 8, TrumpStaged = 9, TrumpStagedFallback = 10,
    CardPlayed = 11, CardAutoPlayed = 12, SeatAbandoned = 13, SeatReclaimed = 14, RoundClosed = 15,
    InitialPrivate = 16, RemainingPrivate = 17
}

// Metadata only, not a wire message or an authorization decision. In particular,
// no generic payload, committed event object, account ID, card, hand, deck, seed,
// nonce or private deal proof can be carried by this type.
internal sealed class RoundEventEnvelopeV1
{
    public int SchemaVersion => 1;
    public Guid MatchId { get; }
    public long RoundId { get; }
    public Guid EventId { get; }
    public long Sequence { get; }
    public long StateVersion { get; }
    public string RulesetVersion { get; }
    public DateTimeOffset Timestamp { get; }
    public RoundEventKindV1 Kind { get; }
    public RoundEventVisibilityV1 Visibility { get; }
    public int? RecipientSeat { get; }

    private RoundEventEnvelopeV1(Guid matchId, long roundId, Guid eventId, long sequence, long stateVersion,
        string rulesetVersion, DateTimeOffset timestamp, RoundEventKindV1 kind,
        RoundEventVisibilityV1 visibility, int? recipientSeat)
    {
        MatchId = matchId;
        RoundId = roundId;
        EventId = eventId;
        Sequence = sequence;
        StateVersion = stateVersion;
        RulesetVersion = rulesetVersion;
        Timestamp = timestamp;
        Kind = kind;
        Visibility = visibility;
        RecipientSeat = recipientSeat;
    }

    // The caller must supply the authoritative match and round context of an
    // already committed event, not a client claim. The existing match audit
    // assigns a unique action ID per match and an increasing post-event cursor.
    // A boundary event cross-checks the round; another event's round context
    // must come from the verified authority/replay cursor. This method checks
    // envelope shape only, not game rules, persistence or participant access.
    public static RoundEventEnvelopeV1 FromCommittedRoundEvent(Guid matchId, long roundId, MatchEventV1 committed)
    {
        ArgumentNullException.ThrowIfNull(committed);
        if (matchId == Guid.Empty || roundId is < 1 or > int.MaxValue || committed.ActionId == Guid.Empty ||
            committed.Sequence <= 0 || committed.StateVersion != committed.Sequence ||
            committed.Timestamp == default || committed.Timestamp.Offset != TimeSpan.Zero ||
            committed.RulesetVersion != ClassicRules.ImmutableId)
            throw new ArgumentException("Invalid committed round event metadata.", nameof(committed));

        var kind = committed.Kind switch
        {
            "cut-selected" when IsSeat(committed.ActorSeat) && committed.PublicValue is >= 1 and <= 51 => RoundEventKindV1.CutSelected,
            "cut-fallback" when committed.ActorSeat == -1 && committed.PublicValue is >= 1 and <= 51 => RoundEventKindV1.CutFallback,
            "round-started" when committed.ActorSeat == -1 && committed.PublicValue == roundId => RoundEventKindV1.RoundStarted,
            "deal-initial" when committed.ActorSeat == -1 && committed.PublicValue == E04DealPlan.Cursor(0) => RoundEventKindV1.DealInitial,
            "deal-second" when committed.ActorSeat == -1 && committed.PublicValue == E04DealPlan.Cursor(1) => RoundEventKindV1.DealSecond,
            "deal-final" when committed.ActorSeat == -1 && committed.PublicValue == E04DealPlan.Cursor(2) => RoundEventKindV1.DealFinal,
            "trump-selected" when IsSeat(committed.ActorSeat) && committed.PublicValue is >= 0 and <= 3 => RoundEventKindV1.TrumpSelected,
            "trump-fallback" when IsSeat(committed.ActorSeat) && committed.PublicValue is >= 0 and <= 3 => RoundEventKindV1.TrumpFallback,
            "trump-staged" when IsSeat(committed.ActorSeat) && committed.PublicValue is >= 0 and <= 3 => RoundEventKindV1.TrumpStaged,
            "trump-staged-fallback" when IsSeat(committed.ActorSeat) && committed.PublicValue is >= 0 and <= 3 => RoundEventKindV1.TrumpStagedFallback,
            "card-played" when IsSeat(committed.ActorSeat) && committed.PublicValue is >= 0 and < 52 => RoundEventKindV1.CardPlayed,
            "card-auto-played" when IsSeat(committed.ActorSeat) && committed.PublicValue is >= 0 and < 52 => RoundEventKindV1.CardAutoPlayed,
            "seat-abandoned" when IsSeat(committed.ActorSeat) && committed.PublicValue is > 0 => RoundEventKindV1.SeatAbandoned,
            "seat-reclaimed" when IsSeat(committed.ActorSeat) && committed.PublicValue is > 0 => RoundEventKindV1.SeatReclaimed,
            "round-closed" when committed.ActorSeat == -1 && committed.PublicValue == roundId => RoundEventKindV1.RoundClosed,
            _ => throw new ArgumentException("Unsupported or malformed committed round event.", nameof(committed))
        };

        return new(matchId, roundId, committed.ActionId, committed.Sequence, committed.StateVersion,
            committed.RulesetVersion, committed.Timestamp, kind, RoundEventVisibilityV1.Public, null);
    }

    // A future seat-private projection may carry separate metadata tied to its
    // committed public deal cursor, but never be converted to public metadata.
    // The projection does not represent another authority-state mutation.
    // The trusted caller supplies a stable unique delivery ID for retry and must
    // validate match/seat authorization before attaching any private card data.
    public RoundEventEnvelopeV1 CreatePrivateDealMetadata(Guid eventId, int recipientSeat)
    {
        if (Visibility != RoundEventVisibilityV1.Public || eventId == Guid.Empty ||
            eventId == EventId || !IsSeat(recipientSeat))
            throw new ArgumentException("Invalid private deal metadata.");
        var kind = Kind switch
        {
            RoundEventKindV1.DealInitial => RoundEventKindV1.InitialPrivate,
            RoundEventKindV1.DealSecond or RoundEventKindV1.DealFinal => RoundEventKindV1.RemainingPrivate,
            _ => throw new InvalidOperationException("Private deal metadata requires a committed packet cursor.")
        };
        return new(MatchId, RoundId, eventId, Sequence, StateVersion, RulesetVersion, Timestamp,
            kind, RoundEventVisibilityV1.SeatPrivate, recipientSeat);
    }

    private static bool IsSeat(int seat) => seat is >= 0 and <= 3;
}
