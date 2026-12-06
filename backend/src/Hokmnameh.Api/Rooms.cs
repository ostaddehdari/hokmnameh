using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Hokmnameh.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hokmnameh.Api;

public sealed record CreateRoomRequest(string? Mode);
public sealed record RoomView(Guid Id, string Code, string Mode, string RulesetVersion, int PlayerCount, int Phase, bool Started,
    string? CutPhase = null, DateTimeOffset? CutDeadline = null);
public sealed record JoinRoomResponse(RoomView Room, int Seat);
public sealed record SetTrumpRequest(int Suit);
public sealed record PlayCardRequest(int Card);
public sealed record CutCardRequest(int CutIndex, Guid ActionId, long StateVersion);
public sealed record VersionedTrumpRequest(int Suit, Guid ActionId, long StateVersion);
public sealed record VersionedPlayRequest(int Card, Guid ActionId, long StateVersion);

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
    private E04Round? _pendingCutRound;
    private int _pendingHakem;
    private DateTimeOffset _cutDeadline;
    private readonly HashSet<Guid> _cutActions = new();
    public Guid Id { get; }
    public string Code { get; }
    public string Mode { get; }
    public string RulesetVersion { get; }
    public DateTimeOffset CreatedAt { get; }

    public GameRoom(Guid id, string code, string mode, Guid owner, int turnSeconds, string rulesetVersion,
        TimeProvider? timeProvider = null, IMatchEventStore? eventStore = null, bool requireCut = false)
    {
        if (string.IsNullOrWhiteSpace(rulesetVersion)) throw new ArgumentException("Ruleset version is required", nameof(rulesetVersion));
        Id = id; Code = code; Mode = mode; _players[0] = owner;
        _game = new HokmGame(id);
        _audit = new MatchAudit(id, eventStore);
        _participantStore = eventStore as IMatchParticipantStore;
        _checkpointStore = eventStore as IMatchCheckpointStore;
        RulesetVersion = rulesetVersion;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requireCut = requireCut;
        CreatedAt = _timeProvider.GetUtcNow();
        _turnSeconds = Math.Clamp(turnSeconds, 10, 120);
        // A free room has no round events yet, but its owner and invite must survive
        // in the durable roster before it can be advertised to other players.
        try { _participantStore?.RegisterParticipant(Id, owner, 0, RulesetVersion); }
        catch { _faulted = true; throw; }
        if (mode == "practice")
        {
            for (int i = 1; i < 4; i++) _bots[i] = true;
            BeginRound(0);
        }
        else { ResetDeadline(); Checkpoint(); }
    }

    internal static GameRoom Restore(RoomCheckpointV1 checkpoint, ReplayBundleV1 bundle,
        IMatchEventStore store, int turnSeconds, TimeProvider? timeProvider = null)
    {
        if (checkpoint.MatchId != bundle.MatchId)
            throw new GameRuleException("Checkpoint and replay match IDs differ");
        var replay = MatchReplay.Rebuild(bundle);
        return new GameRoom(checkpoint, replay, bundle.Events, store, turnSeconds, timeProvider);
    }

    private GameRoom(RoomCheckpointV1 checkpoint, ReplayResultV1 replay,
        IReadOnlyList<MatchEventV1> events, IMatchEventStore store, int turnSeconds, TimeProvider? timeProvider)
    {
        if (checkpoint.MatchId == Guid.Empty || checkpoint.Seats.Length != 4 ||
            checkpoint.Seats[0] == null || checkpoint.Seats.Where(x => x.HasValue).Distinct().Count() !=
                checkpoint.Seats.Count(x => x.HasValue) ||
            checkpoint.StateVersion != replay.StateVersion || checkpoint.TurnDeadline.Offset != TimeSpan.Zero ||
            checkpoint.InviteCode.Length != 8 || checkpoint.InviteCode !=
                checkpoint.MatchId.ToString("N")[..8].ToUpperInvariant() ||
            checkpoint.GameMode is not ("free" or "practice") ||
            (checkpoint.GameMode == "practice" && checkpoint.Seats.Skip(1).Any(x => x.HasValue)) ||
            (checkpoint.GameMode == "free" && replay.Game.Round > 0 && checkpoint.Seats.Any(x => !x.HasValue)) ||
            replay.Game.Phase == GamePhase.Finished ||
            // The prepared E-04 seed for a pending cut is not persisted yet.
            (checkpoint.RequiresCut && replay.Game.Phase == GamePhase.Waiting &&
                checkpoint.Seats.All(x => x.HasValue)))
            throw new GameRuleException("Room cannot be safely restored");
        Id = checkpoint.MatchId; Code = checkpoint.InviteCode; Mode = checkpoint.GameMode;
        RulesetVersion = ClassicRules.ImmutableId;
        _players = (Guid?[])checkpoint.Seats.Clone();
        if (Mode == "practice") for (var i = 1; i < 4; i++) _bots[i] = true;
        _game = replay.Game;
        _audit = MatchAudit.Restore(Id, store, events);
        _participantStore = store as IMatchParticipantStore;
        _checkpointStore = store as IMatchCheckpointStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        CreatedAt = _timeProvider.GetUtcNow();
        _turnSeconds = Math.Clamp(turnSeconds, 10, 120);
        _requireCut = checkpoint.RequiresCut;
        _turnDeadline = checkpoint.TurnDeadline;
        var lastRoundStart = events.ToList().FindLastIndex(e => e.Kind == "round-started");
        foreach (var e in events.Skip(lastRoundStart + 1))
            if (e.Kind is "card-auto-played" or "trump-fallback" or "trump-staged-fallback" &&
                e.ActorSeat >= 0 && !_bots[e.ActorSeat])
                _humanAutoPlayed[e.ActorSeat] = true;
        // A cut fallback belongs to the current round even though it precedes round-started.
        if (lastRoundStart > 0 && events[lastRoundStart - 1].Kind == "cut-fallback")
        {
            var cutter = (replay.Game.Hakem + 3) % 4;
            if (!_bots[cutter]) _humanAutoPlayed[cutter] = true;
        }
    }

    public RoomView View()
    {
        lock (_lock) return new RoomView(Id, Code, Mode, RulesetVersion, _players.Count(p => p.HasValue) + _bots.Count(b => b),
            (int)_game.Phase, _game.Round > 0 || _pendingCutRound != null,
            _pendingCutRound == null ? null : "CUT_PENDING", _pendingCutRound == null ? null : _cutDeadline);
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
            var signed = _game.Round > 0 ? _audit.Sign(Id, seat, _game.Snapshot(seat)) : null;
            return new { room = View(), game = signed?.Snapshot, snapshotProof = signed == null ? null : new { signed.StateVersion, signed.Signature },
                stateVersion = _audit.StateVersion,
                cutStateVersion = _pendingCutRound == null ? (long?)null : _audit.StateVersion,
                isYourCut = _pendingCutRound != null && seat == CutterSeat(_pendingHakem),
                turnDeadline = _pendingCutRound == null ? (DateTimeOffset?)_turnDeadline : null,
                isYourTurn = _pendingCutRound == null && _game.Turn == seat &&
                    (_game.Phase == GamePhase.ChoosingTrump || _game.Phase == GamePhase.Playing) };
        }
    }
    private static int CutterSeat(int hakem) => (hakem + 3) % 4;

    public void Cut(Guid identity, CutCardRequest command)
    {
        lock (_lock)
        {
            EnsureHealthy();
            int seat = SeatOf(identity) ?? throw new CutCommandException("cut_not_member", 403);
            if (command.ActionId == Guid.Empty) throw new CutCommandException("invalid_cut_action_id", 400);
            if (_cutActions.Contains(command.ActionId)) throw new CutCommandException("duplicate_cut_action", 409);
            if (_pendingCutRound == null) throw new CutCommandException("cut_not_pending", 409);
            if (seat != CutterSeat(_pendingHakem)) throw new CutCommandException("wrong_cutter", 403);
            if (command.StateVersion != _audit.StateVersion) throw new CutCommandException("stale_cut_state", 409);
            if (_timeProvider.GetUtcNow() >= _cutDeadline) throw new CutCommandException("cut_deadline_expired", 410);
            if (command.CutIndex is < 1 or > 51) throw new CutCommandException("invalid_cut_index", 400);
            FinalizeCut(seat, command.CutIndex, command.ActionId, false);
        }
    }
    public void ChooseTrump(Guid identity, int suit)
    {
        lock (_lock)
        {
            int seat = SeatOf(identity) ?? throw new GameRuleException("Not a room member");
            EnsureHealthy();
            EnsureTurnDeadline(GamePhase.ChoosingTrump, "trump_deadline_expired");
            if (_requireCut) DealTrump(seat, suit, "trump-staged");
            else { _game.ChooseTrump(seat, suit); Record(seat, "trump-selected", suit); }
            ResetDeadline();
            Checkpoint();
        }
    }
    public void ChooseTrump(Guid identity, VersionedTrumpRequest command)
    {
        lock (_lock)
        {
            EnsurePlayerCommand(identity, command.ActionId, command.StateVersion);
            int seat = SeatOf(identity)!.Value;
            EnsureTurnDeadline(GamePhase.ChoosingTrump, "trump_deadline_expired");
            if (_requireCut) DealTrump(seat, command.Suit, "trump-staged", command.ActionId);
            else { _game.ChooseTrump(seat, command.Suit); Record(seat, "trump-selected", command.Suit, actionId: command.ActionId); }
            ResetDeadline();
            Checkpoint();
        }
    }
    public void Play(Guid identity, int card)
    {
        lock (_lock)
        {
            int seat = SeatOf(identity) ?? throw new GameRuleException("Not a room member");
            EnsureHealthy();
            EnsureTurnDeadline(GamePhase.Playing, "card_deadline_expired");
            _game.Play(seat, card); Record(seat, "card-played", card);
            if (_game.Phase == GamePhase.Waiting || _game.Phase == GamePhase.Finished)
                CloseRound();
            ResetDeadline();
            Checkpoint();
        }
    }
    public void Play(Guid identity, VersionedPlayRequest command)
    {
        lock (_lock)
        {
            EnsurePlayerCommand(identity, command.ActionId, command.StateVersion);
            int seat = SeatOf(identity)!.Value;
            EnsureTurnDeadline(GamePhase.Playing, "card_deadline_expired");
            _game.Play(seat, command.Card);
            Record(seat, "card-played", command.Card, actionId: command.ActionId);
            if (_game.Phase == GamePhase.Waiting || _game.Phase == GamePhase.Finished) CloseRound();
            ResetDeadline();
            Checkpoint();
        }
    }
    private void EnsurePlayerCommand(Guid identity, Guid actionId, long stateVersion)
    {
        EnsureHealthy();
        if (SeatOf(identity) == null) throw new CutCommandException("command_not_member", 403);
        if (actionId == Guid.Empty) throw new CutCommandException("invalid_action_id", 400);
        if (_audit.ContainsAction(actionId)) throw new CutCommandException("duplicate_action", 409);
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
        // The transition and both cursors are independent audit events for authority replay.
        try
        {
            _game.SelectTrump(seat, suit); Record(seat, kind, suit, actionId: actionId);
            _game.AdvanceDeal(); Record(-1, "deal-second", E04DealPlan.Cursor(1));
            _game.AdvanceDeal(); Record(-1, "deal-final", E04DealPlan.Cursor(2));
        }
        catch (GameRuleException) when (_game.Phase == GamePhase.ChoosingTrump) { throw; }
        catch { _faulted = true; throw; }
    }
    private void EnsureHealthy()
    {
        if (_faulted) throw new InvalidOperationException("Match authority is quarantined after audit failure");
    }
    private void Checkpoint()
    {
        if (_checkpointStore == null) return;
        try
        {
            _checkpointStore.SaveCheckpoint(new RoomCheckpointV1(Id, _audit.StateVersion, Code, Mode,
                _requireCut, (Guid?[])_players.Clone(), _pendingCutRound == null ? _turnDeadline : _cutDeadline));
        }
        catch { _faulted = true; throw; }
    }
    private void Record(int seat, string kind, int? value = null, E04Round? proof = null,
        Guid? actionId = null, RoundOutcomeV1? outcome = null)
    {
        try
        {
            _audit.Append(new CommandV1(_audit.StateVersion + 1, actionId ?? Guid.NewGuid(), seat, RulesetVersion,
                _timeProvider.GetUtcNow(), _audit.StateVersion, kind), value, proof, outcome);
        }
        catch { _faulted = true; throw; }
    }
    private void BeginRound(int hakem)
    {
        EnsureHealthy();
        Array.Fill(_humanAutoPlayed, false);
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
            Record(-1, "round-started", _game.Round + 1, prepared);
            try { _game.StartRound(hakem, prepared); ResetDeadline(); Checkpoint(); }
            catch { _faulted = true; throw; }
        }
    }

    private void CloseRound()
    {
        var tricks = _game.Tricks;
        var winner = tricks[0] >= ClassicRules.TricksToWinRound ? 0 :
            tricks[1] >= ClassicRules.TricksToWinRound ? 1 : -1;
        if (winner < 0) throw new GameRuleException("Cannot close round without a winner");
        var eligible = 0;
        for (int seat = 0; seat < 4; seat++)
            if (_players[seat].HasValue && !_bots[seat] && !_humanAutoPlayed[seat]) eligible |= 1 << seat;
        Record(-1, "round-closed", _game.Round, outcome: new RoundOutcomeV1(winner, eligible));
    }

    private void FinalizeCut(int actorSeat, int index, Guid actionId, bool fallback)
    {
        var pending = _pendingCutRound ?? throw new InvalidOperationException("No pending cut");
        if (fallback && !_bots[CutterSeat(_pendingHakem)]) _humanAutoPlayed[CutterSeat(_pendingHakem)] = true;
        try
        {
            using var prepared = E04Shuffle.Create(Id, pending.RoundNumber, RulesetVersion,
                pending.Seed, pending.Nonce, index);
            Record(actorSeat, fallback ? "cut-fallback" : "cut-selected", index, actionId: actionId);
            if (!fallback) _cutActions.Add(actionId);
            Record(-1, "round-started", _game.Round + 1, prepared);
            _game.StartRound(_pendingHakem, prepared);
            Record(-1, "deal-initial", E04DealPlan.Cursor(0));
            ResetDeadline();
        }
        catch { _faulted = true; throw; }
        finally { pending.Dispose(); _pendingCutRound = null; }
        Checkpoint();
    }

    public bool Tick()
    {
        lock (_lock)
        {
            if (_faulted) return false;
            if (_pendingCutRound != null)
            {
                int cutter = CutterSeat(_pendingHakem);
                if (!_bots[cutter] && _timeProvider.GetUtcNow() < _cutDeadline) return false;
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
            if (!_bots[seat] && !timerExpired) return false;
            if (_game.Phase == GamePhase.ChoosingTrump)
            { int suit = HokmBot.PickTrump(_game, seat);
              if (!_bots[seat]) _humanAutoPlayed[seat] = true;
              if (_requireCut) DealTrump(seat, suit, "trump-staged-fallback");
              else { _game.ChooseTrump(seat, suit); Record(seat, "trump-fallback", suit); } }
            else
            {
                int card = HokmBot.ChooseCard(_game, seat, 1); _game.Play(seat, card);
                if (!_bots[seat]) _humanAutoPlayed[seat] = true;
                Record(seat, "card-auto-played", card);
                if (_game.Phase == GamePhase.Waiting || _game.Phase == GamePhase.Finished)
                    CloseRound();
            }
            ResetDeadline(); Checkpoint(); return true;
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
            object payload;
            lock (_lock)
            {
                EnsureHealthy();
                var signed = _game.Round > 0 ? _audit.Sign(Id, client.Seat, _game.Snapshot(client.Seat)) : null;
                payload = new { type = "state", roomId = Id, state = signed?.Snapshot,
                    snapshotProof = signed == null ? null : new { signed.StateVersion, signed.Signature },
                    stateVersion = _audit.StateVersion,
                    room = View(), cutStateVersion = _pendingCutRound == null ? (long?)null : _audit.StateVersion,
                    isYourCut = _pendingCutRound != null && client.Seat == CutterSeat(_pendingHakem),
                    turnDeadline = _pendingCutRound == null ? (DateTimeOffset?)_turnDeadline : null };
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions.Default);
            try
            {
                // Push is replaceable state: never queue unbounded snapshots behind a slow socket.
                if (!await client.WriteLock.WaitAsync(0, ct)) continue;
                try
                {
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

    public RoomDirectory(IConfiguration config, ILogger<RoomDirectory>? logger = null)
    {
        _turnSeconds = config.GetValue<int?>("Hokm:TurnSeconds") ?? 30;
        _rulesetVersion = ResolveRulesetVersion(config);
        _connectionString = config.GetConnectionString("Postgres");
        _auditKey = config.GetValue<string>("Hokm:AuditKeyBase64");
        if (string.IsNullOrEmpty(_connectionString) || string.IsNullOrEmpty(_auditKey)) return;
        foreach (var mode in new[] { "free", "practice" })
        {
            var store = new PostgresMatchStore(_connectionString, _auditKey, mode);
            foreach (var checkpoint in store.LoadCheckpoints())
            {
                try
                {
                    using var bundle = store.LoadReplay(checkpoint.MatchId);
                    if (bundle.AuditSequence != checkpoint.StateVersion)
                        throw new GameRuleException("Checkpoint is behind the event ledger");
                    var room = GameRoom.Restore(checkpoint, bundle, store, _turnSeconds);
                    if (!_rooms.TryAdd(room.Id, room) || !_codes.TryAdd(room.Code, room.Id))
                    {
                        _rooms.TryRemove(room.Id, out _);
                        throw new GameRuleException("Duplicate recovered room code");
                    }
                }
                catch (Exception e)
                {
                    // Fail closed per room. Never reveal proof/hand/seed in diagnostics.
                    logger?.LogWarning("Room recovery quarantined {RoomId}: {ErrorType}",
                        checkpoint.MatchId, e.GetType().Name);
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

    public GameRoom Create(Guid owner, string mode, bool requireCut = false)
    {
        if (mode != "free" && mode != "practice") throw new GameRuleException("Supported modes: free, practice");
        if (string.IsNullOrEmpty(_connectionString) || string.IsNullOrEmpty(_auditKey))
            throw new InvalidOperationException("Room creation requires PostgreSQL and Hokm:AuditKeyBase64");
        var id = Guid.NewGuid();
        // Human readable invites are intentionally not credentials.
        var code = id.ToString("N")[..8].ToUpperInvariant();
        // Capture once at match creation. Later configuration/default changes cannot alter an active match.
        var room = new GameRoom(id, code, mode, owner, _turnSeconds, _rulesetVersion,
            eventStore: new PostgresMatchStore(_connectionString, _auditKey, mode), requireCut: requireCut);
        if (!_rooms.TryAdd(id, room)) throw new InvalidOperationException("Failed to register room");
        _codes[code] = id;
        return room;
    }
    public GameRoom Get(Guid id) => _rooms.TryGetValue(id, out var value) ? value : throw new KeyNotFoundException("Room missing");
    public GameRoom GetByCode(string code) => _codes.TryGetValue(code, out var id) ? Get(id) : throw new KeyNotFoundException("Room code missing");
    public IEnumerable<GameRoom> ActiveRooms() => _rooms.Values;
}

public sealed class MatchTicker(RoomDirectory directory, ILogger<MatchTicker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            foreach (var room in directory.ActiveRooms())
                try { if (room.Tick()) await room.BroadcastAsync(stoppingToken); }
                catch (Exception e) { logger.LogError(e, "Room tick failed: {RoomId}", room.Id); }
    }
}
