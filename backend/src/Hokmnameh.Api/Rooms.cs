using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Hokmnameh.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hokmnameh.Api;

public sealed record CreateRoomRequest(string? Mode, int? PracticeDifficulty = null);
public sealed record RoomView(Guid Id, string Code, string Mode, string RulesetVersion, int PlayerCount, int Phase, bool Started,
    string? CutPhase = null, DateTimeOffset? CutDeadline = null, int? PracticeDifficulty = null);
public sealed record JoinRoomResponse(RoomView Room, int Seat);
public sealed record SetTrumpRequest(int Suit);
public sealed record PlayCardRequest(int Card);
public sealed record CutCardRequest(int CutIndex, Guid ActionId, long StateVersion);
public sealed record VersionedTrumpRequest(int Suit, Guid ActionId, long StateVersion);
public sealed record VersionedPlayRequest(int Card, Guid ActionId, long StateVersion);
public sealed record SeatControlRequest(int ControlEpoch, Guid ActionId);
public sealed record RoundCommandResult(bool Replayed, object State);

public sealed class CutCommandException(string code, int statusCode) : Exception(code)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

internal sealed class ClientSocket(WebSocket socket, int seat)
{
    public WebSocket Socket { get; } = socket;
    public int Seat { get; } = seat;
    public SemaphoreSlim WriteLock { get; } = new(1, 1);
    public long LastAckVersion = -1;
}

public sealed class GameRoom
{
    private readonly object _lock = new();
    private readonly Guid?[] _players = new Guid?[4];
    private readonly bool[] _bots = new bool[4];
    private readonly bool[] _humanAutoPlayed = new bool[4];
    private readonly bool[] _abandoned = new bool[4];
    private readonly int[] _controlEpoch = new int[4];
    private readonly ConcurrentDictionary<Guid, ClientSocket> _clients = new();
    private readonly HokmGame _game;
    private readonly MatchAudit _audit;
    private readonly IMatchParticipantStore? _participantStore;
    private readonly IMatchCheckpointStore? _checkpointStore;
    private bool _faulted;
    private readonly TimeProvider _timeProvider;
    private DateTimeOffset _turnDeadline;
    private int _turnSeconds;
    private readonly bool _requireCut;
    private readonly int _practiceDifficulty;
    private E04Round? _pendingCutRound;
    private int _pendingHakem;
    private DateTimeOffset _cutDeadline;
    public Guid Id { get; }
    public string Code { get; }
    public string Mode { get; }
    public string RulesetVersion { get; }
    public DateTimeOffset CreatedAt { get; }

    public GameRoom(Guid id, string code, string mode, Guid owner, int turnSeconds, string rulesetVersion,
        TimeProvider? timeProvider = null, IMatchEventStore? eventStore = null, bool requireCut = false, int? practiceDifficulty = null)
    {
        _practiceDifficulty = ResolvePracticeDifficulty(mode, practiceDifficulty);
        if (string.IsNullOrWhiteSpace(rulesetVersion)) throw new ArgumentException("Ruleset version is required", nameof(rulesetVersion));
        if (eventStore is PostgresMatchStore && rulesetVersion != ClassicRules.ImmutableId)
            throw new GameRuleException("Invalid durable room ruleset");
        Id = id; Code = code; Mode = mode; _players[0] = owner;
        _game = new HokmGame(id);
        _audit = new MatchAudit(id, eventStore);
        _participantStore = eventStore is IMatchTransitionStore ? null : eventStore as IMatchParticipantStore;
        _checkpointStore = eventStore as IMatchCheckpointStore;
        RulesetVersion = rulesetVersion;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requireCut = requireCut;
        CreatedAt = _timeProvider.GetUtcNow();
        _turnSeconds = Math.Clamp(turnSeconds, 10, 120);
        // Transition stores persist the owner and invite together in the first checkpoint.
        try { _participantStore?.RegisterParticipant(Id, owner, 0, RulesetVersion); }
        catch { _faulted = true; throw; }
        if (mode == "practice")
        {
            for (int i = 1; i < 4; i++) _bots[i] = true;
            BeginRound(0);
        }
        else { ResetDeadline(); Checkpoint(); }
    }

    // Only an Academy room may choose a bot level. A human-seat fallback
    // always uses the same intermediate policy, independent of the requester.
    internal static int ResolvePracticeDifficulty(string mode, int? difficulty)
    {
        if (mode != "free" && mode != "practice")
            throw new GameRuleException("Supported modes: free, practice");
        if (difficulty.HasValue && (mode != "practice" || difficulty.Value < HokmBot.Beginner || difficulty.Value > HokmBot.Hard))
            throw new GameRuleException("Practice difficulty must be 0, 1 or 2 and is allowed only in practice rooms");
        return difficulty ?? HokmBot.Intermediate;
    }

    internal static GameRoom Restore(RoomCheckpointV1 checkpoint, ReplayBundleV1 bundle,
        IMatchEventStore store, int turnSeconds, TimeProvider? timeProvider = null)
    {
        if (checkpoint.MatchId != bundle.MatchId)
            throw new GameRuleException("Checkpoint and replay match IDs differ");
        E04Round? pending = store is PostgresMatchStore durable ? durable.LoadPendingCut(checkpoint, bundle.Ruleset) : null;
        return RestoreConsistent(checkpoint, bundle, store, turnSeconds, pending, timeProvider);
    }

    // The production startup path supplies all inputs from one DB snapshot.
    internal static GameRoom RestoreConsistent(RoomCheckpointV1 checkpoint, ReplayBundleV1 bundle,
        IMatchEventStore store, int turnSeconds, E04Round? pending, TimeProvider? timeProvider = null)
    {
        try
        {
            if (checkpoint.MatchId != bundle.MatchId)
                throw new GameRuleException("Checkpoint and replay match IDs differ");
            if(checkpoint.GameMode=="ranked"&&store is not PostgresMatchStore {IsRankedWorker:true})
                throw new GameRuleException("Ranked sessions require committed worker authority");
            for (int i = 0; i < bundle.Events.Count; i++)
            {
                var e = bundle.Events[i];
                if (!checkpoint.RequiresCut && (e.Kind is "cut-selected" or "cut-fallback" or
                    "deal-initial" or "deal-second" or "deal-final" or "trump-staged" or "trump-staged-fallback"))
                    throw new GameRuleException("Checkpoint cut protocol mismatch");
                if (checkpoint.RequiresCut && e.Kind == "round-started" &&
                    (i == 0 || bundle.Events[i - 1].Kind is not ("cut-selected" or "cut-fallback")))
                    throw new GameRuleException("Checkpoint is missing committed cut");
            }
            var replay = MatchReplay.Rebuild(bundle);
            return new GameRoom(checkpoint, replay, bundle.Events, store, turnSeconds, timeProvider, pending);
        }
        catch { pending?.Dispose(); throw; }
    }

    private GameRoom(RoomCheckpointV1 checkpoint, ReplayResultV1 replay,
        IReadOnlyList<MatchEventV1> events, IMatchEventStore store, int turnSeconds, TimeProvider? timeProvider,
        E04Round? pending)
    {
        if (checkpoint.MatchId == Guid.Empty || checkpoint.Seats.Length != 4 ||
            checkpoint.Seats[0] == null || checkpoint.Seats.Where(x => x.HasValue).Distinct().Count() !=
                checkpoint.Seats.Count(x => x.HasValue) ||
            checkpoint.StateVersion != replay.StateVersion || checkpoint.TurnDeadline.Offset != TimeSpan.Zero ||
            checkpoint.InviteCode.Length != 8 || checkpoint.InviteCode !=
                checkpoint.MatchId.ToString("N")[..8].ToUpperInvariant() ||
            checkpoint.GameMode is not ("free" or "practice" or "ranked") ||
            (checkpoint.GameMode=="ranked"&&(!checkpoint.RequiresCut||checkpoint.Seats.Any(x=>!x.HasValue))) ||
            checkpoint.PracticeDifficulty < HokmBot.Beginner || checkpoint.PracticeDifficulty > HokmBot.Hard ||
            (checkpoint.GameMode != "practice" && checkpoint.PracticeDifficulty != HokmBot.Intermediate) ||
            (checkpoint.GameMode == "practice" && checkpoint.Seats.Skip(1).Any(x => x.HasValue)) ||
            (checkpoint.GameMode == "free" && replay.Game.Round > 0 && checkpoint.Seats.Any(x => !x.HasValue)) ||
            replay.Game.Phase == GamePhase.Finished ||
            // A legacy waiting checkpoint is ambiguous (there could have been an
            // unsealed pending cut after a completed round). Never reshuffle it.
            (checkpoint.RequiresCut && replay.Game.Phase == GamePhase.Waiting &&
                !checkpoint.SealedCutCapable &&
                (checkpoint.GameMode == "practice" || checkpoint.Seats.All(x => x.HasValue))) ||
            (pending == null) != (checkpoint.PendingRound == null) ||
            (pending != null && (!checkpoint.RequiresCut || replay.Game.Phase != GamePhase.Waiting ||
                pending.RoundNumber != (ulong)(replay.Game.Round + 1) ||
                pending.MatchId != checkpoint.MatchId ||
                (checkpoint.GameMode != "practice" && checkpoint.Seats.Any(x => !x.HasValue)))))
            throw new GameRuleException("Room cannot be safely restored");
        Id = checkpoint.MatchId; Code = checkpoint.InviteCode; Mode = checkpoint.GameMode;
        RulesetVersion = ClassicRules.ImmutableId;
        _players = (Guid?[])checkpoint.Seats.Clone();
        if (Mode == "practice") for (var i = 1; i < 4; i++) _bots[i] = true;
        _game = replay.Game;
        _audit = MatchAudit.Restore(Id, store, events);
        _participantStore = store is IMatchTransitionStore ? null : store as IMatchParticipantStore;
        _checkpointStore = store as IMatchCheckpointStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        CreatedAt = _timeProvider.GetUtcNow();
        _turnSeconds = Math.Clamp(turnSeconds, 10, 120);
        _requireCut = checkpoint.RequiresCut;
        _practiceDifficulty = checkpoint.PracticeDifficulty;
        _turnDeadline = checkpoint.TurnDeadline;
        if (pending != null)
        {
            _pendingCutRound = pending;
            _pendingHakem = _game.Hakem;
            _cutDeadline = checkpoint.TurnDeadline;
        }
        var lastRoundStart = events.ToList().FindLastIndex(e => e.Kind == "round-started");
        int roundBoundary = pending != null ? events.ToList().FindLastIndex(e => e.Kind == "round-closed") :
            events.Take(Math.Max(lastRoundStart, 0)).ToList().FindLastIndex(e => e.Kind == "round-closed");
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (e.Kind is "seat-abandoned" or "seat-reclaimed")
            {
                if (e.ActorSeat is < 0 or > 3 || !_players[e.ActorSeat].HasValue ||
                    e.PublicValue != _controlEpoch[e.ActorSeat] + 1 ||
                    _abandoned[e.ActorSeat] == (e.Kind == "seat-abandoned"))
                    throw new GameRuleException("Invalid restored seat control");
                _controlEpoch[e.ActorSeat]++;
                _abandoned[e.ActorSeat] = e.Kind == "seat-abandoned";
                if (i > roundBoundary && _abandoned[e.ActorSeat]) _humanAutoPlayed[e.ActorSeat] = true;
            }
            if (i == roundBoundary)
                for (int seat = 0; seat < 4; seat++) _humanAutoPlayed[seat] = _abandoned[seat];
        }
        foreach (var e in events.Skip(roundBoundary + 1))
            if (e.Kind is "card-auto-played" or "trump-fallback" or "trump-staged-fallback" &&
                e.ActorSeat >= 0 && !_bots[e.ActorSeat])
                _humanAutoPlayed[e.ActorSeat] = true;
        // A cut fallback belongs to the current round even though it precedes round-started.
        if (pending == null && lastRoundStart > 0 && events[lastRoundStart - 1].Kind == "cut-fallback")
        {
            var cutter = (replay.Game.Hakem + 3) % 4;
            if (!_bots[cutter]) _humanAutoPlayed[cutter] = true;
        }
    }

    public RoomView View()
    {
        lock (_lock) return new RoomView(Id, Code, Mode, RulesetVersion, _players.Count(p => p.HasValue) + _bots.Count(b => b),
            (int)_game.Phase, _game.Round > 0 || _pendingCutRound != null,
            _pendingCutRound == null ? null : "CUT_PENDING", _pendingCutRound == null ? null : _cutDeadline,
            Mode == "practice" ? _practiceDifficulty : null);
    }
    public int? SeatOf(Guid identity)
    {
        lock (_lock)
            for (int i = 0; i < 4; i++) if (_players[i] == identity) return i;
        return null;
    }
    public JoinRoomResponse Join(Guid identity)
    {
        lock (_lock)
        {
            EnsureHealthy();
            for (int i = 0; i < 4; i++) if (_players[i] == identity) return new JoinRoomResponse(View(), i);
            if (Mode == "ranked") throw new GameRuleException("Ranked seats are allocated, never joined by invite");
            if (Mode == "practice") throw new GameRuleException("Practice room has only one human seat");
            if (_game.Round != 0) throw new GameRuleException("Match already started");
            for (int i = 0; i < 4; i++)
                if (!_players[i].HasValue && !_bots[i])
                {
                    try { _participantStore?.RegisterParticipant(Id, identity, i, RulesetVersion); }
                    catch { _faulted = true; throw; }
                    _players[i] = identity;
                    if (_players.All(p => p.HasValue)) BeginRound(0);
                    else Checkpoint();
                    return new JoinRoomResponse(View(), i);
                }
            throw new GameRuleException("Room full");
        }
    }
    public object State(Guid identity)
    {
        lock (_lock)
        {
            EnsureHealthy();
            var seat = SeatOf(identity) ?? throw new GameRuleException("Not a room member");
            return StateForSeat(seat);
        }
    }

    internal object Resume(Guid identity, long afterStateVersion)
    {
        lock (_lock)
        {
            EnsureHealthy();
            int seat = SeatOf(identity) ?? throw new CutCommandException("resume_not_member", 403);
            if (afterStateVersion > _audit.StateVersion)
                throw new CutCommandException("resume_cursor_ahead", 409);
            return StateForSeat(seat);
        }
    }

    // Called with the room lock held. Command acknowledgements capture their own
    // committed version rather than reading a later tick's snapshot after a broadcast.
    private object StateForSeat(int seat)
    {
        var signed = _game.Round > 0 ? _audit.Sign(Id, seat, _game.Snapshot(seat)) : null;
        var deals = SeatPrivateRoundDealV1.AtCommittedBoundary(Id, seat,
            _pendingCutRound == null ? signed : null, _audit);
        return new { room = View(), game = signed?.Snapshot, snapshotProof = signed == null ? null : new { signed.StateVersion, signed.Signature },
            publicRoundDeals = deals.Public, privateRoundDeals = deals.Private,
            stateVersion = _audit.StateVersion,
            cutStateVersion = _pendingCutRound == null ? (long?)null : _audit.StateVersion,
            isYourCut = _pendingCutRound != null && seat == CutterSeat(_pendingHakem) && !BotControls(seat),
            turnDeadline = _pendingCutRound == null ? (DateTimeOffset?)_turnDeadline : null,
            isYourTurn = IsYourTurn(seat), yourControl = ControlName(seat), controlEpoch = _controlEpoch[seat],
            seatControls = Enumerable.Range(0, 4).Select(ControlName).ToArray() };
    }
    private static int CutterSeat(int hakem) => (hakem + 3) % 4;
    private bool BotControls(int seat) => _bots[seat] || _abandoned[seat];
    private string ControlName(int seat) => _bots[seat] ? "practice-bot" : _abandoned[seat] ? "replacement-bot" :
        _players[seat].HasValue ? "human" : "empty";
    private bool IsYourTurn(int seat) => !_abandoned[seat] && _pendingCutRound == null &&
        ((_game.Phase == GamePhase.ChoosingTrump && _game.Hakem == seat) ||
         (_game.Phase == GamePhase.Playing && _game.Turn == seat));

    // Explicit handover is distinct from a missed deadline/network interruption. No
    // automatic sanction is inferred. The room lock is the control boundary and the
    // durable event sequence fences every versioned move after a transition.
    public void Leave(Guid identity, SeatControlRequest command) => TransitionControl(identity, true, command);
    public void Reclaim(Guid identity, SeatControlRequest command) => TransitionControl(identity, false, command);
    private void TransitionControl(Guid identity, bool abandoned, SeatControlRequest command)
    {
        lock (_lock)
        {
            EnsureHealthy();
            int seat = SeatOf(identity) ?? throw new CutCommandException("command_not_member", 403);
            if (command.ActionId == Guid.Empty) throw new CutCommandException("invalid_action_id", 400);
            string kind = abandoned ? "seat-abandoned" : "seat-reclaimed";
            if (_audit.FindAction(command.ActionId) is { } original)
            {
                if (original.ActorSeat == seat && original.Kind == kind &&
                    original.PublicValue == (long)command.ControlEpoch + 1) return;
                throw new CutCommandException("duplicate_action", 409);
            }
            if (command.ControlEpoch != _controlEpoch[seat])
                throw new CutCommandException("stale_control_epoch", 409);
            if (_game.Phase == GamePhase.Finished || (_game.Phase == GamePhase.Waiting && _pendingCutRound == null))
                throw new CutCommandException("control_not_active", 409);
            if (_abandoned[seat] == abandoned) return;
            int epoch = checked(_controlEpoch[seat] + 1);
            CommitTransition(new[] { Transition(1, seat, kind, epoch, actionId: command.ActionId) },
                _pendingCutRound);
            _controlEpoch[seat] = epoch;
            _abandoned[seat] = abandoned;
            if (abandoned) _humanAutoPlayed[seat] = true;
        }
    }
    private void EnsureHumanControl(int seat)
    {
        if (BotControls(seat)) throw new CutCommandException("seat_controlled_by_bot", 409);
    }
    private void EnsureLegacyControl(int seat)
    {
        EnsureHumanControl(seat);
        if (_controlEpoch[seat] > 0) throw new CutCommandException("versioned_command_required", 409);
    }

    public RoundCommandResult Cut(Guid identity, CutCardRequest command)
    {
        lock (_lock)
        {
            EnsureHealthy();
            int seat = SeatOf(identity) ?? throw new CutCommandException("cut_not_member", 403);
            if (ReplayRoundCommand(seat, command.ActionId, command.StateVersion, "cut-selected",
                command.CutIndex, "duplicate_cut_action") is { } replay) return replay;
            EnsureHumanControl(seat);
            if (command.ActionId == Guid.Empty) throw new CutCommandException("invalid_cut_action_id", 400);
            if (_pendingCutRound == null) throw new CutCommandException("cut_not_pending", 409);
            if (seat != CutterSeat(_pendingHakem)) throw new CutCommandException("wrong_cutter", 403);
            if (command.StateVersion != _audit.StateVersion) throw new CutCommandException("stale_cut_state", 409);
            if (_timeProvider.GetUtcNow() >= _cutDeadline) throw new CutCommandException("cut_deadline_expired", 410);
            if (command.CutIndex is < 1 or > 51) throw new CutCommandException("invalid_cut_index", 400);
            FinalizeCut(seat, command.CutIndex, command.ActionId, false);
            return new(false, StateForSeat(seat));
        }
    }
    public void ChooseTrump(Guid identity, int suit)
    {
        lock (_lock)
        {
            int seat = SeatOf(identity) ?? throw new GameRuleException("Not a room member");
            EnsureHealthy();
            EnsureLegacyControl(seat);
            EnsureTurnDeadline(GamePhase.ChoosingTrump, "trump_deadline_expired");
            if (_requireCut) { DealTrump(seat, suit, "trump-staged"); return; }
            _game.ChooseTrump(seat, suit);
            ResetDeadline();
            CommitTransition(new[] { Transition(1, seat, "trump-selected", suit) });
        }
    }
    public RoundCommandResult ChooseTrump(Guid identity, VersionedTrumpRequest command)
    {
        lock (_lock)
        {
            int seat = ResolvePlayerCommandSeat(identity);
            string kind = _requireCut ? "trump-staged" : "trump-selected";
            if (ReplayRoundCommand(seat, command.ActionId, command.StateVersion, kind,
                command.Suit, "duplicate_action") is { } replay) return replay;
            EnsureHumanControl(seat);
            if (command.ActionId == Guid.Empty) throw new CutCommandException("invalid_action_id", 400);
            EnsureCommandVersion(command.StateVersion);
            EnsureTurnDeadline(GamePhase.ChoosingTrump, "trump_deadline_expired");
            if (_requireCut) DealTrump(seat, command.Suit, kind, command.ActionId);
            else
            {
                _game.ChooseTrump(seat, command.Suit);
                ResetDeadline();
                CommitTransition(new[] { Transition(1, seat, kind, command.Suit, actionId: command.ActionId) });
            }
            return new(false, StateForSeat(seat));
        }
    }

    // The first event in each command batch records the input cursor as
    // sequence - 1. Recovery rebuilds this index from the committed log.
    private RoundCommandResult? ReplayRoundCommand(int seat, Guid actionId, long stateVersion,
        string kind, int value, string conflictCode)
    {
        if (_audit.FindAction(actionId) is not { } committed) return null;
        if (committed.ActorSeat != seat || committed.Kind != kind || committed.PublicValue != value ||
            committed.Sequence - 1 != stateVersion)
            throw new CutCommandException(conflictCode, 409);
        return new(true, StateForSeat(seat));
    }
    public object Play(Guid identity, int card)
    {
        lock (_lock)
        {
            int seat = SeatOf(identity) ?? throw new GameRuleException("Not a room member");
            EnsureHealthy();
            EnsureLegacyControl(seat);
            EnsureTurnDeadline(GamePhase.Playing, "card_deadline_expired");
            CommitCard(seat, card, false);
            return StateForSeat(seat);
        }
    }
    public object Play(Guid identity, VersionedPlayRequest command)
    {
        lock (_lock)
        {
            int seat = ResolvePlayerCommandSeat(identity);
            EnsureHumanControl(seat);
            if (command.ActionId == Guid.Empty) throw new CutCommandException("invalid_action_id", 400);
            if (_audit.ContainsAction(command.ActionId)) throw new CutCommandException("duplicate_action", 409);
            EnsureCommandVersion(command.StateVersion);
            EnsureTurnDeadline(GamePhase.Playing, "card_deadline_expired");
            CommitCard(seat, command.Card, false, command.ActionId);
            return StateForSeat(seat);
        }
    }
    private int ResolvePlayerCommandSeat(Guid identity)
    {
        EnsureHealthy();
        return SeatOf(identity) ?? throw new CutCommandException("command_not_member", 403);
    }

    private void EnsureCommandVersion(long stateVersion)
    {
        if (stateVersion != _audit.StateVersion) throw new CutCommandException("stale_state", 409);
    }
    // Called with the room lock held. Tick and manual commands must agree on
    // the same cutoff, even if the background worker has not run this turn yet.
    private void EnsureTurnDeadline(GamePhase phase, string code)
    {
        if (_pendingCutRound == null && _game.Phase == phase && _timeProvider.GetUtcNow() >= _turnDeadline)
            throw new CutCommandException(code, 410);
    }

    private void ResetDeadline() => _turnDeadline = _timeProvider.GetUtcNow().AddSeconds(
        _requireCut && _game.Phase == GamePhase.ChoosingTrump ? 20 : _turnSeconds);
    private void DealTrump(int seat, int suit, string kind, Guid? actionId = null)
    {
        // All three events retain independent sequence numbers while PostgreSQL commits
        // the entire transition and its final cursor checkpoint atomically.
        try
        {
            _game.SelectTrump(seat, suit);
            _game.AdvanceDeal(); _game.AdvanceDeal();
            ResetDeadline();
            CommitTransition(new[]
            {
                Transition(1, seat, kind, suit, actionId: actionId),
                Transition(2, -1, "deal-second", E04DealPlan.Cursor(1)),
                Transition(3, -1, "deal-final", E04DealPlan.Cursor(2))
            });
        }
        catch (GameRuleException) when (_game.Phase == GamePhase.ChoosingTrump) { throw; }
        catch { _faulted = true; throw; }
    }
    private void EnsureHealthy()
    {
        if (_faulted) throw new InvalidOperationException("Match authority is quarantined after audit failure");
        if (_checkpointStore is PostgresMatchStore { ActorFence: { CanServe: false } })
            throw new CutCommandException("match_actor_unavailable", 503);
    }

    internal bool MaintainActorLease()
    {
        lock (_lock)
        {
            if (_checkpointStore is not PostgresMatchStore { ActorFence: { } fence }) return true;
            if (_faulted || !fence.RenewIfDue()) return false;
            if (_game.Phase == GamePhase.Finished) fence.Complete();
            return true;
        }
    }

    internal void DisconnectActorSockets()
    {
        lock (_lock)
        {
            _faulted = true;
            _pendingCutRound?.Dispose();
            _pendingCutRound = null;
            _audit.Dispose();
            foreach (var socket in _clients.Values)
                try { socket.Socket.Abort(); }
                catch (ObjectDisposedException) { }
            _clients.Clear();
        }
    }
    private void Checkpoint()
    {
        if (_checkpointStore == null) return;
        try
        {
            var checkpoint = new RoomCheckpointV1(Id, _audit.StateVersion, Code, Mode,
                _requireCut, (Guid?[])_players.Clone(), _pendingCutRound == null ? _turnDeadline : _cutDeadline,
                PracticeDifficulty: _practiceDifficulty);
            if (_checkpointStore is IMatchTransitionStore durable)
                durable.SaveCheckpoint(checkpoint with { PendingRound = (long?)_pendingCutRound?.RoundNumber }, _pendingCutRound);
            else _checkpointStore.SaveCheckpoint(checkpoint);
        }
        catch { _faulted = true; throw; }
    }
    private TransitionEventV1 Transition(int offset, int seat, string kind, int? value = null,
        E04Round? proof = null, Guid? actionId = null, RoundOutcomeV1? outcome = null)
    {
        long version = _audit.StateVersion + offset;
        return new TransitionEventV1(new CommandV1(version, actionId ?? Guid.NewGuid(), seat,
            RulesetVersion, _timeProvider.GetUtcNow(), version - 1, kind), value, proof, outcome);
    }
    private void CommitTransition(IReadOnlyList<TransitionEventV1> events, E04Round? pendingCut = null)
    {
        try
        {
            _audit.AppendTransition(events, new RoomCheckpointV1(Id, _audit.StateVersion + events.Count,
                Code, Mode, _requireCut, (Guid?[])_players.Clone(), pendingCut == null ? _turnDeadline : _cutDeadline,
                (long?)pendingCut?.RoundNumber, PracticeDifficulty: _practiceDifficulty), pendingCut);
        }
        catch { _faulted = true; throw; }
    }
    private void BeginRound(int hakem)
    {
        EnsureHealthy();
        for (int seat = 0; seat < 4; seat++) _humanAutoPlayed[seat] = _abandoned[seat];
        try
        {
            for (int seat = 0; seat < 4; seat++)
                if (_players[seat] is Guid accountId)
                    _participantStore?.RegisterParticipant(Id, accountId, seat, RulesetVersion);
        }
        catch { _faulted = true; throw; }
        var prepared = E04Shuffle.CreateRandom(Id, (ulong)(_game.Round + 1), RulesetVersion);
        if (_requireCut)
        {
            _pendingCutRound = prepared;
            _pendingHakem = hakem;
            _cutDeadline = _timeProvider.GetUtcNow().AddSeconds(8);
            Checkpoint();
            return;
        }
        using (prepared)
        {
            try
            {
                _game.StartRound(hakem, prepared); ResetDeadline();
                CommitTransition(new[] { Transition(1, -1, "round-started", _game.Round, prepared) });
            }
            catch { _faulted = true; throw; }
        }
    }

    private RoundOutcomeV1 RoundOutcome()
    {
        var tricks = _game.Tricks;
        var winner = tricks[0] >= ClassicRules.TricksToWinRound ? 0 :
            tricks[1] >= ClassicRules.TricksToWinRound ? 1 : -1;
        if (winner < 0) throw new GameRuleException("Cannot close round without a winner");
        var eligible = 0;
        for (int seat = 0; seat < 4; seat++)
            if (_players[seat].HasValue && !_bots[seat] && !_humanAutoPlayed[seat]) eligible |= 1 << seat;
        return new RoundOutcomeV1(winner, eligible);
    }

    private void CommitCard(int seat, int card, bool automatic, Guid? actionId = null)
    {
        _game.Play(seat, card);
        try
        {
            if (automatic && !_bots[seat]) _humanAutoPlayed[seat] = true;
            var events = new List<TransitionEventV1> { Transition(1, seat,
                automatic ? "card-auto-played" : "card-played", card, actionId: actionId) };
            if (_game.Phase is GamePhase.Waiting or GamePhase.Finished)
                events.Add(Transition(2, -1, "round-closed", _game.Round, outcome: RoundOutcome()));
            ResetDeadline();
            CommitTransition(events);
        }
        catch { _faulted = true; throw; }
    }

    private void FinalizeCut(int actorSeat, int index, Guid actionId, bool fallback)
    {
        var pending = _pendingCutRound ?? throw new InvalidOperationException("No pending cut");
        if (fallback && !_bots[CutterSeat(_pendingHakem)]) _humanAutoPlayed[CutterSeat(_pendingHakem)] = true;
        try
        {
            using var prepared = E04Shuffle.Create(Id, pending.RoundNumber, RulesetVersion,
                pending.Seed, pending.Nonce, index);
            _game.StartRound(_pendingHakem, prepared);
            ResetDeadline();
            CommitTransition(new[]
            {
                Transition(1, actorSeat, fallback ? "cut-fallback" : "cut-selected", index, actionId: actionId),
                Transition(2, -1, "round-started", _game.Round, prepared),
                Transition(3, -1, "deal-initial", E04DealPlan.Cursor(0))
            });
        }
        catch { _faulted = true; throw; }
        finally { pending.Dispose(); _pendingCutRound = null; }
    }

    public bool Tick()
    {
        lock (_lock)
        {
            if (_faulted) return false;
            if (_pendingCutRound != null)
            {
                int cutter = CutterSeat(_pendingHakem);
                if (!BotControls(cutter) && _timeProvider.GetUtcNow() < _cutDeadline) return false;
                FinalizeCut(-1, _pendingCutRound.CutIndex, Guid.NewGuid(), true);
                return true;
            }
            if (_game.Round == 0 || _game.Phase == GamePhase.Finished) return false;
            if (_game.Phase == GamePhase.Waiting)
            {
                BeginRound(_game.Hakem); return true;
            }
            int seat = _game.Phase == GamePhase.ChoosingTrump ? _game.Hakem : _game.Turn;
            bool timerExpired = _timeProvider.GetUtcNow() >= _turnDeadline;
            if (!BotControls(seat) && !timerExpired) return false;
            if (_game.Phase == GamePhase.ChoosingTrump)
            { int suit = HokmBot.PickTrump(_game.Snapshot(seat));
              if (!_bots[seat]) _humanAutoPlayed[seat] = true;
              if (_requireCut) { DealTrump(seat, suit, "trump-staged-fallback"); return true; }
              _game.ChooseTrump(seat, suit);
              ResetDeadline();
              CommitTransition(new[] { Transition(1, seat, "trump-fallback", suit) }); }
            else
            {
                int difficulty = _bots[seat] ? _practiceDifficulty : HokmBot.Intermediate;
                int card = HokmBot.ChooseCard(_game, seat, difficulty); CommitCard(seat, card, true);
            }
            return true;
        }
    }

    public void RegisterSocket(Guid socketId, WebSocket ws, Guid identity)
    {
        lock (_lock)
        {
            EnsureHealthy();
            int seat = SeatOf(identity) ?? throw new GameRuleException("Not a room member");
            _clients[socketId] = new ClientSocket(ws, seat);
        }
    }
    public void RemoveSocket(Guid socketId) => _clients.TryRemove(socketId, out _);
    public void Acknowledge(Guid socketId, long version)
    {
        if (!_clients.TryGetValue(socketId, out var client)) return;
        lock (_lock)
        {
            if (version >= 0 && version <= _audit.StateVersion && version > client.LastAckVersion)
                client.LastAckVersion = version;
        }
    }
    public async Task PongAsync(Guid socketId, CancellationToken ct)
    {
        if (!_clients.TryGetValue(socketId, out var client) || client.Socket.State != WebSocketState.Open) return;
        if (!await client.WriteLock.WaitAsync(0, ct)) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var payload = Encoding.UTF8.GetBytes("{\"type\":\"pong\"}");
            await client.Socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, timeout.Token);
        }
        catch (WebSocketException) { _clients.TryRemove(socketId, out _); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { _clients.TryRemove(socketId, out _); }
        finally { client.WriteLock.Release(); }
    }
    public async Task BroadcastAsync(CancellationToken ct = default)
    {
        foreach (var kv in _clients)
        {
            var client = kv.Value;
            if (client.Socket.State != WebSocketState.Open) continue;
            try
            {
                // Push is replaceable state: never queue unbounded snapshots behind a slow socket.
                if (!await client.WriteLock.WaitAsync(0, ct)) continue;
                try
                {
                    // Capture only after acquiring this socket's writer fence.
                    // Otherwise an older broadcast can resume after a newer one
                    // and deliver a regressive version to the client's mailbox.
                    object payload;
                    lock (_lock)
                    {
                        EnsureHealthy();
                        var signed = _game.Round > 0 ? _audit.Sign(Id, client.Seat, _game.Snapshot(client.Seat)) : null;
                        var deals = SeatPrivateRoundDealV1.AtCommittedBoundary(Id, client.Seat,
                            _pendingCutRound == null ? signed : null, _audit);
                        payload = new { type = "state", roomId = Id, state = signed?.Snapshot,
                            snapshotProof = signed == null ? null : new { signed.StateVersion, signed.Signature },
                            publicRoundDeals = deals.Public, privateRoundDeals = deals.Private,
                            stateVersion = _audit.StateVersion,
                            room = View(), cutStateVersion = _pendingCutRound == null ? (long?)null : _audit.StateVersion,
                            isYourCut = _pendingCutRound != null && client.Seat == CutterSeat(_pendingHakem) && !BotControls(client.Seat),
                            turnDeadline = _pendingCutRound == null ? (DateTimeOffset?)_turnDeadline : null,
                            isYourTurn = IsYourTurn(client.Seat), yourControl = ControlName(client.Seat), controlEpoch = _controlEpoch[client.Seat],
                            seatControls = Enumerable.Range(0, 4).Select(ControlName).ToArray() };
                    }
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions.Default);
                    using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sendTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                    await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true,
                        sendTimeout.Token);
                }
                finally { client.WriteLock.Release(); }
            }
            catch (WebSocketException) { _clients.TryRemove(kv.Key, out _); }
            catch (ObjectDisposedException) { _clients.TryRemove(kv.Key, out _); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { _clients.TryRemove(kv.Key, out _); }
        }
    }
}

public static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new() { IncludeFields = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

public sealed class RoomDirectory
{
    private readonly ConcurrentDictionary<Guid, GameRoom> _rooms = new();
    private readonly ConcurrentDictionary<string, Guid> _codes = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _turnSeconds;
    private readonly string _rulesetVersion;
    private readonly string? _connectionString;
    private readonly string? _auditKey;
    private readonly MatchActorOwnership? _actors;
    private readonly MatchActorValkeyHints? _hints;
    private readonly object _actorAdmission = new();

    internal int TickConcurrency => _actors?.TickConcurrency ?? 1;
    internal bool UsesFencedActors => _actors != null;

    public RoomDirectory(IConfiguration config, ILogger<RoomDirectory>? logger = null)
    {
        _turnSeconds = config.GetValue<int?>("Hokm:TurnSeconds") ?? 30;
        _rulesetVersion = ResolveRulesetVersion(config);
        _connectionString = config.GetConnectionString("Postgres");
        _auditKey = config.GetValue<string>("Hokm:AuditKeyBase64");
        _actors = MatchActorOwnership.Configure(config, _connectionString);
        _hints = _actors == null ? null : MatchActorValkeyHints.Configure(config);
        if (_actors != null && string.IsNullOrWhiteSpace(_auditKey))
            throw new InvalidOperationException("Match actor audit key is required.");
        if (_actors != null) return; // Startup recovery runs off the request path.
        if (string.IsNullOrEmpty(_connectionString) || string.IsNullOrEmpty(_auditKey)) return;
        foreach (var mode in new[] { "free", "practice" })
        {
            var store = new PostgresMatchStore(_connectionString, _auditKey, mode);
            foreach (var checkpoint in store.LoadCheckpoints())
            {
                try
                {
                    var recovered = store.LoadRecovery(checkpoint.MatchId);
                    if (!recovered.HasValue) continue;
                    var (current, loadedBundle, pending) = recovered.Value;
                    using var bundle = loadedBundle;
                    var room = GameRoom.RestoreConsistent(current, bundle, store, _turnSeconds, pending);
                    if (!_rooms.TryAdd(room.Id, room))
                    {
                        pending?.Dispose();
                        throw new GameRuleException("Duplicate recovered room");
                    }
                    if (!_codes.TryAdd(room.Code, room.Id))
                    {
                        _rooms.TryRemove(room.Id, out _);
                        pending?.Dispose();
                        throw new GameRuleException("Duplicate recovered room code");
                    }
                }
                catch (Exception e)
                {
                    // Fail closed per room. Never reveal proof/hand/seed in diagnostics.
                    logger?.LogWarning("Room recovery quarantined {ErrorType}", e.GetType().Name);
                }
            }
        }
    }

    private static string ResolveRulesetVersion(IConfiguration config)
    {
        var configured = config.GetValue<string>("Hokm:RulesetVersion") ?? ClassicRules.ImmutableId;
        if (!string.Equals(configured, ClassicRules.ImmutableId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported ruleset version: {configured}");
        return configured;
    }

    public GameRoom Create(Guid owner, string mode, bool requireCut = false, int? practiceDifficulty = null)
    {
        GameRoom.ResolvePracticeDifficulty(mode, practiceDifficulty);
        if (_actors == null) return CreateLocal(owner, mode, requireCut, practiceDifficulty);
        lock (_actorAdmission)
        {
            if (_rooms.Count >= _actors.MaxRooms) throw new CutCommandException("match_actor_capacity", 503);
            return CreateLocal(owner, mode, requireCut, practiceDifficulty);
        }
    }

    private GameRoom CreateLocal(Guid owner, string mode, bool requireCut, int? practiceDifficulty)
    {
        if (string.IsNullOrEmpty(_connectionString) || string.IsNullOrEmpty(_auditKey))
            throw new InvalidOperationException("Room creation requires PostgreSQL and Hokm:AuditKeyBase64");
        var id = Guid.NewGuid();
        // Human readable invites are intentionally not credentials.
        var code = id.ToString("N")[..8].ToUpperInvariant();
        // Capture once at match creation. Later configuration/default changes cannot alter an active match.
        var room = new GameRoom(id, code, mode, owner, _turnSeconds, _rulesetVersion,
            eventStore: new PostgresMatchStore(_actors?.Database ?? _connectionString, _auditKey, mode,
                _actors?.Bind(id, allowNew: true)), requireCut: requireCut,
            practiceDifficulty: practiceDifficulty);
        if (!_rooms.TryAdd(id, room)) throw new InvalidOperationException("Failed to register room");
        if (_actors != null && !_codes.TryAdd(code, id))
        {
            _rooms.TryRemove(id, out _);
            room.DisconnectActorSockets();
            throw new CutCommandException("match_actor_invite_conflict", 503);
        }
        if (_actors == null) _codes[code] = id;
        return room;
    }

    internal async Task RecoverActorBatchAsync(ILogger logger, CancellationToken ct)
    {
        if (_actors == null || _auditKey == null) return;
        Guid? hint = _hints == null ? null : await _hints.PollAsync(_actors.WorkerId, ct);
        foreach (var candidate in await _actors.CandidatesAsync(hint, ct))
        {
            ct.ThrowIfCancellationRequested();
            lock (_actorAdmission)
            {
                if (_rooms.Count >= _actors.MaxRooms) break;
                if (_rooms.ContainsKey(candidate.MatchId)) continue;
                var fence = _actors.Bind(candidate.MatchId, allowNew: false);
                if (!fence.TryClaimExisting(candidate.Mode)) continue;
                var store = new PostgresMatchStore(_actors.Database, _auditKey, candidate.Mode, fence);
                try
                {
                    var recovered = store.LoadRecovery(candidate.MatchId);
                    if (!recovered.HasValue) { fence.DeferRecovery(); continue; }
                    var (current, loadedBundle, pending) = recovered.Value;
                    using var bundle = loadedBundle;
                    var room = GameRoom.RestoreConsistent(current, bundle, store, _turnSeconds, pending);
                    if (!fence.CanServe || _codes.ContainsKey(room.Code))
                    {
                        room.DisconnectActorSockets();
                        fence.DeferRecovery();
                        continue;
                    }
                    _rooms[room.Id] = room;
                    _codes[room.Code] = room.Id;
                }
                catch (GameRuleException)
                {
                    fence.DeferRecovery();
                    logger.LogWarning("Match actor recovery rejected replay or checkpoint");
                }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    fence.DeferRecovery();
                    logger.LogWarning("Match actor recovery rejected sealed proof");
                }
            }
        }
    }

    internal async Task RetireLocalActorAsync(GameRoom room, CancellationToken ct)
    {
        if (_actors == null) return;
        lock (_actorAdmission)
        {
            if (!_rooms.TryRemove(new KeyValuePair<Guid, GameRoom>(room.Id, room))) return;
            _codes.TryRemove(new KeyValuePair<string, Guid>(room.Code, room.Id));
            room.DisconnectActorSockets();
        }
        if (_hints != null) await _hints.HintAsync(room.Id, ct);
    }

    internal Task PruneActorHistoryAsync(CancellationToken ct) =>
        _actors?.PruneHistoryAsync(ct) ?? Task.CompletedTask;

    public GameRoom Get(Guid id) => _rooms.TryGetValue(id, out var value) ? value : throw new KeyNotFoundException("Room missing");
    public GameRoom GetByCode(string code) => _codes.TryGetValue(code, out var id) ? Get(id) : throw new KeyNotFoundException("Room code missing");
    public IEnumerable<GameRoom> ActiveRooms() => _rooms.Values;
}

public sealed class MatchTicker(RoomDirectory directory, ILogger<MatchTicker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => directory.UsesFencedActors
        ? Task.WhenAll(RunTicksAsync(stoppingToken), RecoverActorsAsync(stoppingToken))
        : RunTicksAsync(stoppingToken);

    private async Task RunTicksAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!directory.UsesFencedActors)
                foreach (var room in directory.ActiveRooms()) await TickOneAsync(room, stoppingToken);
            else
                await Parallel.ForEachAsync(directory.ActiveRooms(), new ParallelOptions
                {
                    MaxDegreeOfParallelism = directory.TickConcurrency,
                    CancellationToken = stoppingToken
                }, TickOneAsync);
        }
    }

    private async ValueTask TickOneAsync(GameRoom room, CancellationToken ct)
    {
        try
        {
            if (!room.MaintainActorLease()) { await directory.RetireLocalActorAsync(room, ct); return; }
            if (room.Tick()) await room.BroadcastAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { logger.LogWarning("Room tick failed {ErrorType}", e.GetType().Name); }
    }

    private async Task RecoverActorsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        long lastPrune = 0;
        do
        {
            try
            {
                await directory.RecoverActorBatchAsync(logger, ct);
                if (lastPrune == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(lastPrune) >= TimeSpan.FromMinutes(1))
                {
                    await directory.PruneActorHistoryAsync(ct);
                    lastPrune = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { logger.LogWarning("Match actor maintenance failed {ErrorType}", e.GetType().Name); }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }
}
