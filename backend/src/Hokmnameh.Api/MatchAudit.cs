using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Core;

namespace Hokmnameh.Api;

// An append-only in-process audit contract. Durable event storage/replay is S02-W03.
public sealed record CommandV1(long Sequence, Guid ActionId, int ActorSeat, string RulesetVersion,
    DateTimeOffset Timestamp, long StateVersion, string Kind)
{
    public int SchemaVersion => 1;
}
public sealed record MatchEventV1(long Sequence, Guid ActionId, int ActorSeat, string RulesetVersion,
    DateTimeOffset Timestamp, long StateVersion, string Kind, int? PublicValue)
{
    public int SchemaVersion => 1;
}
public sealed record SignedSeatSnapshotV1(Guid RoomId, int Seat, long StateVersion,
    GameSnapshot Snapshot, string Signature);
public sealed record RoundOutcomeV1(int WinningTeam, int EligibleSeats);

public interface IMatchEventStore
{
    void Append(Guid roomId, CommandV1 command, int? publicValue, E04Round? preparedRound,
        RoundOutcomeV1? outcome);
}

public interface IMatchParticipantStore
{
    void RegisterParticipant(Guid roomId, Guid accountId, int seat, string rulesetVersion);
}

public sealed record RoomCheckpointV1(Guid MatchId, long StateVersion, string InviteCode, string GameMode,
    bool RequiresCut, Guid?[] Seats, DateTimeOffset TurnDeadline, long? PendingRound = null,
    bool SealedCutCapable = false, int PracticeDifficulty = HokmBot.Intermediate);

public interface IMatchCheckpointStore
{
    void SaveCheckpoint(RoomCheckpointV1 checkpoint);
}

// Durable implementations commit the checkpoint roster and its optional sealed
// Cut or transition batch together. Older stores can use individual interfaces.
public interface IMatchTransitionStore : IMatchCheckpointStore
{
    void SaveCheckpoint(RoomCheckpointV1 checkpoint, E04Round? pendingCut);
    void AppendTransition(Guid roomId, IReadOnlyList<TransitionEventV1> events, RoomCheckpointV1 checkpoint,
        E04Round? pendingCut = null);
}

public sealed record TransitionEventV1(CommandV1 Command, int? PublicValue = null,
    E04Round? PreparedRound = null, RoundOutcomeV1? Outcome = null);

public sealed class MatchAudit : IDisposable
{
    private readonly Guid _roomId;
    private readonly IMatchEventStore? _store;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly List<MatchEventV1> _events = new();
    private readonly Dictionary<Guid, MatchEventV1> _actions = new();
    public long StateVersion => _events.Count;
    public IReadOnlyList<MatchEventV1> Events => _events.AsReadOnly();
    public bool ContainsAction(Guid actionId) => _actions.ContainsKey(actionId);
    internal MatchEventV1? FindAction(Guid actionId) => _actions.GetValueOrDefault(actionId);

    public MatchAudit() : this(Guid.Empty) { }
    public MatchAudit(Guid roomId, IMatchEventStore? store = null)
    { _roomId = roomId; _store = store; }

    // Rehydrate the authority cursor without appending already committed events.
    internal static MatchAudit Restore(Guid roomId, IMatchEventStore store, IReadOnlyList<MatchEventV1> events)
    {
        var audit = new MatchAudit(roomId, store);
        foreach (var e in events)
        {
            if (e.Sequence != audit.StateVersion + 1 || e.StateVersion != e.Sequence ||
                e.ActionId == Guid.Empty || !audit._actions.TryAdd(e.ActionId, e))
                throw new GameRuleException("Invalid restored audit cursor");
            audit._events.Add(e);
        }
        return audit;
    }

    public void Append(CommandV1 command, int? publicValue = null, E04Round? preparedRound = null,
        RoundOutcomeV1? outcome = null)
    {
        Validate(command, publicValue, preparedRound, outcome, StateVersion);
        _store?.Append(_roomId, command, publicValue, preparedRound, outcome);
        Accept(command, publicValue);
    }

    public void AppendTransition(IReadOnlyList<TransitionEventV1> events, RoomCheckpointV1 checkpoint,
        E04Round? pendingCut = null)
    {
        if (events.Count == 0 || checkpoint.MatchId != _roomId ||
            checkpoint.StateVersion != StateVersion + events.Count ||
            (pendingCut == null) != (checkpoint.PendingRound == null))
            throw new GameRuleException("Invalid transition checkpoint");
        var actions = new HashSet<Guid>();
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            Validate(e.Command, e.PublicValue, e.PreparedRound, e.Outcome, StateVersion + i);
            if (!actions.Add(e.Command.ActionId)) throw new GameRuleException("Duplicate transition action");
        }
        if (_store is IMatchTransitionStore durable)
            durable.AppendTransition(_roomId, events, checkpoint, pendingCut);
        else
        {
            foreach (var e in events) _store?.Append(_roomId, e.Command, e.PublicValue, e.PreparedRound, e.Outcome);
            // In-memory stores intentionally do not receive private pending secrets.
            (_store as IMatchCheckpointStore)?.SaveCheckpoint(checkpoint with { PendingRound = null });
        }
        foreach (var e in events) Accept(e.Command, e.PublicValue);
    }

    private void Validate(CommandV1 command, int? publicValue, E04Round? preparedRound,
        RoundOutcomeV1? outcome, long stateVersion)
    {
        if (command.ActionId == Guid.Empty || command.Sequence != stateVersion + 1 ||
            command.StateVersion != stateVersion || command.ActorSeat < -1 || command.ActorSeat > 3 ||
            command.RulesetVersion != ClassicRules.ImmutableId || command.Timestamp == default ||
            command.Timestamp.Offset != TimeSpan.Zero ||
            string.IsNullOrWhiteSpace(command.Kind) || _actions.ContainsKey(command.ActionId))
            throw new GameRuleException("Invalid or duplicate versioned action");
        if (preparedRound != null && (command.Kind != "round-started" ||
            preparedRound.MatchId != _roomId || preparedRound.RoundNumber != (ulong)publicValue.GetValueOrDefault()))
            throw new GameRuleException("Invalid round proof context");
        if (outcome != null && (command.Kind != "round-closed" || publicValue is null or < 1 ||
            outcome.WinningTeam is < 0 or > 1 || outcome.EligibleSeats is < 0 or > 15))
            throw new GameRuleException("Invalid round outcome context");
    }

    private void Accept(CommandV1 command, int? publicValue)
    {
        var committed = new MatchEventV1(command.Sequence, command.ActionId, command.ActorSeat,
            command.RulesetVersion, command.Timestamp, command.Sequence, command.Kind, publicValue);
        _actions.Add(command.ActionId, committed);
        _events.Add(committed);
    }

    private byte[] Payload(Guid roomId, int seat, long version, GameSnapshot snapshot) =>
        JsonSerializer.SerializeToUtf8Bytes(new { roomId, seat, stateVersion = version, snapshot }, JsonOptions.Default);

    public SignedSeatSnapshotV1 Sign(Guid roomId, int seat, GameSnapshot snapshot)
    {
        if (seat < 0 || seat > 3 || snapshot.yourSeat != seat || roomId == Guid.Empty)
            throw new GameRuleException("Seat mismatch");
        using var hmac = new HMACSHA256(_key);
        var signature = Convert.ToHexString(hmac.ComputeHash(Payload(roomId, seat, StateVersion, snapshot))).ToLowerInvariant();
        return new SignedSeatSnapshotV1(roomId, seat, StateVersion, snapshot, signature);
    }

    public bool Verify(SignedSeatSnapshotV1 signed)
    {
        if (signed.Seat < 0 || signed.Seat > 3 || signed.Snapshot.yourSeat != signed.Seat) return false;
        byte[] provided;
        try { provided = Convert.FromHexString(signed.Signature); }
        catch (FormatException) { return false; }
        using var hmac = new HMACSHA256(_key);
        return CryptographicOperations.FixedTimeEquals(provided,
            hmac.ComputeHash(Payload(signed.RoomId, signed.Seat, signed.StateVersion, signed.Snapshot)));
    }
    public void Dispose() => CryptographicOperations.ZeroMemory(_key);
}
