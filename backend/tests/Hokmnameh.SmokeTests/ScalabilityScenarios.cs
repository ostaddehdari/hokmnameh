using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.RateLimiting;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

internal static class ScalabilityScenarios
{
    private static readonly TimeProvider FixtureClock = new FixedClock();
    private static readonly HashSet<string> WireFields = new(StringComparer.Ordinal)
    {
        "room", "game", "snapshotProof", "publicRoundDeals", "privateRoundDeals", "stateVersion",
        "cutStateVersion", "isYourCut", "turnDeadline", "isYourTurn", "yourControl", "controlEpoch", "seatControls"
    };
    private static readonly HashSet<string> SeatFields = new(StringComparer.Ordinal)
    {
        "phase", "yourSeat", "hakem", "turn", "trump", "round", "hand", "handCounts", "tricksWon",
        "matchPoints", "trick", "lastTrick", "observedVoidSuits", "lastTrickWinner", "winnerTeam",
        "ledSuit", "ruleset", "shuffleAlgorithmId", "shuffleCommitment", "cutIndex", "dealPlanVersion", "dealCursor"
    };
    private static readonly HashSet<string> RoomFields = new(StringComparer.Ordinal)
    {
        "id", "code", "mode", "rulesetVersion", "playerCount", "phase", "started", "cutPhase", "cutDeadline",
        "practiceDifficulty"
    };
    private static readonly HashSet<string> ProofFields = new(StringComparer.Ordinal) { "stateVersion", "signature" };
    private static readonly HashSet<string> PlayedCardFields = new(StringComparer.Ordinal) { "seat", "card" };

    // Explicitly invoked by the opt-in smoke harness entry only. No listeners,
    // network, Docker, real credentials, real accounts, or production state.
    internal static async Task RunAsync(int clients)
    {
        if (clients is not (100 or 500 or 1000 or 4000))
            throw new ArgumentOutOfRangeException(nameof(clients), "Use one of the four synthetic client tiers.");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await RunBoundaryAndFaultScenariosAsync(lifetime.Token);

        int rooms = clients / 4;
        int workers = Math.Clamp(Environment.ProcessorCount, 1, 32);
        var samples = new Samples[rooms];
        var tables = new Table?[rooms];
        long beforeBytes = GC.GetTotalMemory(false);
        using var process = Process.GetCurrentProcess();
        try
        {
            // Every tier keeps all four seats of each table active concurrently.
            // Parallel simulation is bounded independently of connected seats.
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = lifetime.Token };
            await Parallel.ForAsync(0, rooms, parallel, (index, _) =>
            {
                tables[index] = Table.Create();
                return ValueTask.CompletedTask;
            });
            long observationBytes = GC.GetTotalMemory(false);
            var start = Stopwatch.GetTimestamp();
            var cpuStart = process.TotalProcessorTime;
            await Parallel.ForAsync(0, rooms, parallel, async (index, ct) =>
            {
                samples[index] = await ExerciseAsync(tables[index]!, ct);
            });
            var duration = Stopwatch.GetElapsedTime(start);
            var cpu = process.TotalProcessorTime - cpuStart;
            var commandMs = samples.SelectMany(x => x.CommandMs).ToArray();
            var receiveMs = samples.SelectMany(x => x.SnapshotMs).ToArray();
            var reconnectMs = samples.Select(x => x.ReconnectMs).ToArray();
            int resumed = samples.Count(x => x.Resumed);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                format = "hokmnameh-s12-local-scenarios-v1",
                evidenceScope = "process-local-game-room-and-synthetic-socket",
                boundaryAndFaultAssertions = "passed",
                clients,
                rooms,
                workers,
                successfulCommands = commandMs.Length,
                wallTimeMs = duration.TotalMilliseconds,
                processCpuTimeMs = cpu.TotalMilliseconds,
                absoluteProcessCpuPercent = 100 * cpu.TotalMilliseconds / Math.Max(duration.TotalMilliseconds, 0.001),
                logicalCpuCount = Environment.ProcessorCount,
                approximateManagedRetainedBytesDelta = observationBytes - beforeBytes,
                p95RoomCommandMs = P95(commandMs),
                p95SeatSnapshotMs = P95(receiveMs),
                p95LocalReconnectMs = P95(reconnectMs),
                reconnectAttempts = rooms,
                reconnectSuccesses = resumed,
                reconnectSuccessRatio = (double)resumed / rooms,
                databasePoolWaitMs = (double?)null,
                infrastructureCost = (double?)null
            }));
            Require(resumed == rooms, "Every synthetic reconnect must restore its own latest seat.");
        }
        finally
        {
            foreach (var table in tables) table?.Dispose();
        }
    }

    private static double P95(double[] values)
    {
        Array.Sort(values);
        return values[(int)Math.Ceiling(values.Length * 0.95) - 1];
    }

    private static async ValueTask<Samples> ExerciseAsync(Table table, CancellationToken ct)
    {
        var commandMs = new double[5];
        var snapshotMs = new double[4];
        long start = Stopwatch.GetTimestamp();
        table.SelectTrump();
        commandMs[0] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        for (int step = 0; step < 4; step++)
        {
            ct.ThrowIfCancellationRequested();
            var view = Snapshot(table.Room, table.Accounts[0]).GetProperty("game");
            int seat = view.GetProperty("turn").GetInt32();
            int led = view.GetProperty("ledSuit").GetInt32();
            var state = Snapshot(table.Room, table.Accounts[seat]);
            int[] cards = state.GetProperty("game").GetProperty("hand").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var suitCards = led < 0 ? cards : cards.Where(card => card / 13 == led).ToArray();
            int legal = (suitCards.Length == 0 ? cards : suitCards).Min();
            var command = new VersionedPlayRequest(legal, Guid.NewGuid(), Version(state));
            start = Stopwatch.GetTimestamp();
            table.Room.Play(table.Accounts[seat], command);
            commandMs[step + 1] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        for (int seat = 0; seat < table.Accounts.Length; seat++)
        {
            start = Stopwatch.GetTimestamp();
            var state = Snapshot(table.Room, table.Accounts[seat]);
            snapshotMs[seat] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Require(ReadSeat(state) == seat, "Synthetic state must be scoped to its requesting seat.");
        }

        await table.Room.BroadcastAsync(ct);
        var minimumVersion = table.Sockets[0].Version;
        Require(minimumVersion >= 1, "Initial synthetic socket state must exist.");
        start = Stopwatch.GetTimestamp();
        table.ReplaceSocketAt(0);
        await table.Room.BroadcastAsync(ct);
        bool resumed = table.Sockets[0].Seat == 0 && table.Sockets[0].Version >= minimumVersion;
        return new(commandMs, snapshotMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds, resumed);
    }

    private static async Task RunBoundaryAndFaultScenariosAsync(CancellationToken ct)
    {
        // The malformed/foreign-input security drill lives in the release
        // process. This fixture verifies ordinary authenticated boundaries only.
        using var table = Table.Create();
        var nonMember = Guid.NewGuid();
        var before = Snapshot(table.Room, table.Accounts[0]);
        var observedInitialCards = new HashSet<int>();
        for (int seat = 0; seat < 4; seat++)
        {
            var state = Snapshot(table.Room, table.Accounts[seat]);
            Require(ReadSeat(state) == seat, "A read must select only the authenticated seat.");
            AssertProjection(state, seat);
            foreach (var card in state.GetProperty("game").GetProperty("hand").EnumerateArray())
                Require(card.TryGetInt32(out int id) && id is >= 0 and < 52 && observedInitialCards.Add(id),
                    "Synthetic first packets must contain distinct valid cards across seats.");
        }
        Require(observedInitialCards.Count == 20, "Each synthetic account must receive one five-card packet.");
        try
        {
            _ = table.Room.State(nonMember);
            throw new InvalidOperationException("A non-member snapshot must be unavailable.");
        }
        catch (GameRuleException) { }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = "not-used-in-fixture" }).Build();
        var anonymous = new DefaultHttpContext();
        Require(await new AuthService(configuration).ValidateAsync(anonymous.Request, ct) is null,
            "The unauthenticated request must fail before any storage access.");

        var command = new VersionedTrumpRequest(0, Guid.NewGuid(), Version(before));
        ExpectConflict(() => table.Room.ChooseTrump(nonMember, command), 403, "command_not_member");
        Require(Version(Snapshot(table.Room, table.Accounts[0])) == Version(before),
            "A denied normal command must not advance state.");
        table.Room.ChooseTrump(table.Accounts[0], command);
        long committedVersion = Version(Snapshot(table.Room, table.Accounts[0]));
        ExpectConflict(() => table.Room.ChooseTrump(table.Accounts[0], command), 409, "duplicate_action");
        Require(Version(Snapshot(table.Room, table.Accounts[0])) == committedVersion,
            "A normal retry must not advance state twice.");

        // This is a local policy fixture. Live IP partitions and routing still
        // need independent integration acceptance.
        using var limiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20, QueueLimit = 0, Window = TimeSpan.FromMinutes(1), AutoReplenishment = false
        });
        for (var i = 0; i < 20; i++)
        {
            using var lease = limiter.AttemptAcquire();
            Require(lease.IsAcquired, "Admission must accept the configured window budget.");
        }
        using (var excess = limiter.AttemptAcquire())
            Require(!excess.IsAcquired, "Admission must reject a normal excess request.");

        table.Sockets[1].FailNextSend = true;
        await table.Room.BroadcastAsync(ct);
        Require(table.Sockets[0].Version == committedVersion && table.Sockets[1].Version == -1,
            "A synthetic proxy disconnect must not break a healthy socket.");
        await table.Room.BroadcastAsync(ct);
        Require(table.Sockets[1].Version == -1, "A failed transport must be removed from delivery.");
        table.ReplaceSocketAt(1);
        await table.Room.BroadcastAsync(ct);
        Require(table.Sockets[1].Seat == 1 && table.Sockets[1].Version == committedVersion,
            "Replacement transport must get only the current authenticated seat.");

        using var store = new InMemoryTransitionStore();
        using var persistent = Table.Create(store);
        var checkpoint = store.Checkpoint ?? throw new InvalidOperationException("Missing committed fixture checkpoint.");
        long durableVersion = checkpoint.StateVersion;
        var prepared = new VersionedTrumpRequest(0, Guid.NewGuid(), durableVersion);

        // A database outage before commit leaves both event stream and checkpoint
        // unchanged. The mutated worker instance may not serve private state.
        store.FailNextCommit = true;
        try
        {
            persistent.Room.ChooseTrump(persistent.Accounts[0], prepared);
            throw new InvalidOperationException("An unavailable transition should fail closed.");
        }
        catch (SyntheticWriteUnavailableException) { }
        Require(store.Version == durableVersion && store.Checkpoint?.StateVersion == durableVersion,
            "The failed synthetic commit must leave the last complete checkpoint.");
        try
        {
            _ = persistent.Room.State(persistent.Accounts[0]);
            throw new Exception("The failed actor must be unavailable.");
        }
        catch (InvalidOperationException) { }

        // Resume with a fresh worker from only the last committed replay.
        using var replay = store.Capture(persistent.Room.Id);
        var restored = GameRoom.Restore(checkpoint, replay, store, 30, FixtureClock);
        Require(Version(Snapshot(restored, persistent.Accounts[0])) == durableVersion,
            "Replacement actor must start at the committed version.");
        restored.ChooseTrump(persistent.Accounts[0], prepared);
        Require(store.Version == durableVersion + 1 && store.Checkpoint?.StateVersion == durableVersion + 1,
            "An interrupted action may commit once after recovery.");
        ExpectConflict(() => restored.ChooseTrump(persistent.Accounts[0], prepared), 409, "duplicate_action");
        Require(store.Version == durableVersion + 1, "A retried action must not duplicate durable events.");

        // Replay the preconditions against already committed synthetic ledgers.
        // These receipts do not grant, post, or spend anything.
        var player = table.Accounts[0];
        var wallet = WalletLedgerReceipt.FromAuthorizedGrant(Guid.NewGuid(), player, WalletCurrency.Soft, 10, "fixture-v1");
        var first = wallet.CompareLockedState([], new(player, WalletCurrency.Soft, 0));
        Require(first is { Decision: WalletLedgerWriteDecision.Append, Row: not null }, "First wallet receipt must be proposed once.");
        var saved = first.Row ?? throw new InvalidOperationException("Missing fixture receipt.");
        var repeated = wallet.CompareLockedState([saved], new(player, WalletCurrency.Soft, saved.BalanceAfter));
        Require(repeated is { Decision: WalletLedgerWriteDecision.AlreadyRecorded, Row: null },
            "Retry after lost acknowledgement must not propose another grant.");

        var season = RankedSeasonPolicy.WindowContaining(FixtureClock.GetUtcNow());
        var rating = RankedRatingReceipt.FromAdjudicatedMatch(table.Room.Id, Guid.NewGuid(), season, "fixture-v1",
            table.Accounts.Select(account => new RankedRatingChange(account, 100, 101)).ToArray());
        var ladders = table.Accounts.Select(account => new RankedLadderState(account, season.Id, 100)).ToArray();
        Require(rating.CompareLockedState([], ladders) == RankedRatingWriteDecision.InsertWholeBatch,
            "First adjudication must propose one complete rating batch.");
        Require(rating.CompareLockedState(rating.Rows, []) == RankedRatingWriteDecision.AlreadyRecorded,
            "A retried adjudication must not propose duplicate rating writes.");
    }

    private static void ExpectConflict(Action action, int code, string rule)
    {
        try { action(); }
        catch (CutCommandException e)
        {
            Require(e.StatusCode == code && e.Code == rule, "Command refusal reason must agree with the authority contract.");
            return;
        }
        throw new InvalidOperationException("A refused synthetic command was accepted.");
    }

    private static void AssertProjection(JsonElement state, int seat)
    {
        Require(KeysAllowed(state, WireFields) && KeysAllowed(state.GetProperty("room"), RoomFields) &&
            KeysAllowed(state.GetProperty("snapshotProof"), ProofFields), "Seat envelope contains an unapproved field.");
        var view = state.GetProperty("game");
        Require(KeysAllowed(view, SeatFields), "Seat projection contains an unapproved field.");
        var hand = view.GetProperty("hand");
        var counts = view.GetProperty("handCounts");
        Require(hand.GetArrayLength() == 5 && counts.GetArrayLength() == 4 && counts[seat].GetInt32() == hand.GetArrayLength(),
            "The first packet must be scoped to the caller.");
        foreach (var list in new[] { view.GetProperty("trick"), view.GetProperty("lastTrick") })
            foreach (var card in list.EnumerateArray())
                Require(KeysAllowed(card, PlayedCardFields), "A public play contains an unapproved field.");
        Require(state.GetProperty("publicRoundDeals").GetArrayLength() == 0 &&
            state.GetProperty("privateRoundDeals").GetArrayLength() == 0,
            "A legacy synthetic deal without staged events must not expose private packets.");
    }

    private static bool KeysAllowed(JsonElement value, HashSet<string> allowed) =>
        value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(field => allowed.Contains(field.Name));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static JsonElement Snapshot(GameRoom room, Guid account) =>
        JsonSerializer.SerializeToElement(room.State(account), JsonOptions.Default);

    private static int ReadSeat(JsonElement payload) => payload.GetProperty("game").GetProperty("yourSeat").GetInt32();
    private static long Version(JsonElement payload) => payload.GetProperty("stateVersion").GetInt64();

    private sealed record Samples(double[] CommandMs, double[] SnapshotMs, double ReconnectMs, bool Resumed);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class Table : IDisposable
    {
        private readonly Guid[] _keys = new Guid[4];
        internal FixtureSocket[] Sockets { get; } = new FixtureSocket[4];
        internal Guid[] Accounts { get; }
        internal GameRoom Room { get; }

        private Table(GameRoom room, Guid[] accounts)
        {
            Room = room;
            Accounts = accounts;
            for (int seat = 0; seat < 4; seat++) ReplaceSocketAt(seat);
        }

        internal static Table Create(IMatchEventStore? store = null)
        {
            var id = Guid.NewGuid();
            var accounts = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
            var room = new GameRoom(id, id.ToString("N")[..8].ToUpperInvariant(), "free", accounts[0], 30,
                ClassicRules.ImmutableId, FixtureClock, store);
            for (int seat = 1; seat < 4; seat++)
                Require(room.Join(accounts[seat]).Seat == seat, "Synthetic seat roster must remain ordered.");
            return new(room, accounts);
        }

        internal void ReplaceSocketAt(int seat)
        {
            if (Sockets[seat] is { } old)
            {
                Room.RemoveSocket(_keys[seat]);
                old.Dispose();
            }
            _keys[seat] = Guid.NewGuid();
            var socket = new FixtureSocket();
            Room.RegisterSocket(_keys[seat], socket, Accounts[seat]);
            Sockets[seat] = socket;
        }

        internal void SelectTrump()
        {
            long version = Version(Snapshot(Room, Accounts[0]));
            Room.ChooseTrump(Accounts[0], new VersionedTrumpRequest(0, Guid.NewGuid(), version));
        }

        public void Dispose()
        {
            for (int seat = 0; seat < 4; seat++)
            {
                Room.RemoveSocket(_keys[seat]);
                Sockets[seat]?.Dispose();
            }
        }
    }

    private sealed class SyntheticWriteUnavailableException : Exception { }

    private sealed class InMemoryTransitionStore : IMatchEventStore, IMatchTransitionStore, IDisposable
    {
        private readonly List<MatchEventV1> _events = [];
        private readonly List<ReplayRoundSecretV1> _proofs = [];
        internal bool FailNextCommit { get; set; }
        internal RoomCheckpointV1? Checkpoint { get; private set; }
        internal long Version => _events.Count;

        public void Append(Guid roomId, CommandV1 command, int? publicValue, E04Round? preparedRound,
            RoundOutcomeV1? outcome) => throw new InvalidOperationException("Fixture requires atomic transition batches.");

        public void SaveCheckpoint(RoomCheckpointV1 checkpoint) => SaveCheckpoint(checkpoint, null);

        public void SaveCheckpoint(RoomCheckpointV1 checkpoint, E04Round? pendingCut)
        {
            Require(pendingCut == null && checkpoint.StateVersion == Version, "Invalid fixture checkpoint.");
            Checkpoint = checkpoint with { Seats = (Guid?[])checkpoint.Seats.Clone() };
        }

        public void AppendTransition(Guid roomId, IReadOnlyList<TransitionEventV1> events, RoomCheckpointV1 checkpoint,
            E04Round? pendingCut = null)
        {
            if (FailNextCommit)
            {
                FailNextCommit = false;
                throw new SyntheticWriteUnavailableException();
            }
            Require(roomId == checkpoint.MatchId && pendingCut == null && checkpoint.StateVersion == Version + events.Count,
                "Invalid fixture transition.");
            var committed = new List<MatchEventV1>();
            foreach (var entry in events)
            {
                var cmd = entry.Command;
                Require(cmd.Sequence == Version + committed.Count + 1, "Noncontiguous fixture events.");
                committed.Add(new(cmd.Sequence, cmd.ActionId, cmd.ActorSeat, cmd.RulesetVersion, cmd.Timestamp,
                    cmd.Sequence, cmd.Kind, entry.PublicValue));
            }

            foreach (var entry in events)
                if (entry.PreparedRound is { } prepared)
                    _proofs.Add(new((long)prepared.RoundNumber, (byte[])prepared.Seed.Clone(),
                        (byte[])prepared.Nonce.Clone(), prepared.CommitmentHex, prepared.CutIndex, E04Shuffle.AlgorithmId));
            _events.AddRange(committed);
            SaveCheckpoint(checkpoint, pendingCut);
        }

        internal ReplayBundleV1 Capture(Guid match) => new(match, ClassicRules.ImmutableId, Version, _events.ToArray(),
            _proofs.Select(proof => new ReplayRoundSecretV1(proof.Round, (byte[])proof.Seed.Clone(),
                (byte[])proof.Nonce.Clone(), proof.Commitment, proof.Cut, proof.Algorithm)).ToArray());

        public void Dispose()
        {
            foreach (var proof in _proofs) proof.Dispose();
        }
    }

    private sealed class FixtureSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        internal long Version { get; private set; } = -1;
        internal int Seat { get; private set; } = -1;
        internal bool FailNextSend { get; set; }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override WebSocketState State => _state;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() => _state = WebSocketState.Closed;
        public override Task CloseAsync(WebSocketCloseStatus status, string? reason, CancellationToken ct)
        { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? reason, CancellationToken ct) =>
            CloseAsync(status, reason, ct);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct) =>
            Task.FromException<WebSocketReceiveResult>(new NotSupportedException("The synthetic socket only observes output."));
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailNextSend)
            {
                FailNextSend = false;
                throw new WebSocketException("Synthetic transport disconnected.");
            }
            Require(type == WebSocketMessageType.Text && end && buffer.Count <= 16_384,
                "A synthetic read expects one bounded state frame.");
            using var json = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer.Array!, buffer.Offset, buffer.Count));
            var payload = json.RootElement;
            Require(payload.GetProperty("type").GetString() == "state", "Unexpected synthetic socket frame.");
            Version = payload.GetProperty("stateVersion").GetInt64();
            Seat = payload.GetProperty("state").GetProperty("yourSeat").GetInt32();
            return Task.CompletedTask;
        }
    }
}
