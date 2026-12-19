using System.Security.Cryptography;
using System.Text;
using System.Data;
using Hokmnameh.Core;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

// The event ledger and encrypted proof commit in the same PostgreSQL transaction.
// Match actors are fail-stopped if persistence fails. Replay data is internal-only.
public sealed class PostgresMatchStore : IMatchEventStore, IMatchParticipantStore, IMatchTransitionStore
{
    private readonly string _connectionString;
    private readonly byte[] _key;
    private readonly string _mode;
    internal MatchActorFence? ActorFence { get; }
    internal bool IsRankedWorker => _mode == "ranked";
    internal static PostgresMatchStore ForRankedWorker(string connectionString,string keyBase64) =>
        new(connectionString,keyBase64,"ranked",null,true);

    public PostgresMatchStore(string connectionString, string keyBase64, string mode)
        : this(connectionString, keyBase64, mode, null) { }

    internal PostgresMatchStore(string connectionString, string keyBase64, string mode, MatchActorFence? actorFence, bool rankedWorker = false)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ArgumentException("PostgreSQL required");
        byte[] key;
        try { key = Convert.FromBase64String(keyBase64); }
        catch (FormatException e) { throw new ArgumentException("Invalid audit encryption key", e); }
        if (key.Length != 32) throw new ArgumentException("Audit encryption key must be 32 bytes");
        if (mode != "free" && mode != "practice" && !(mode=="ranked"&&rankedWorker&&actorFence==null)) throw new ArgumentException("Invalid mode");
        _connectionString = connectionString; _key = key; _mode = mode;
        ActorFence = actorFence;
    }

    // Validate the V1 envelope before opening an encrypted record. Keep the
    // exact AAD bytes and field sizes of the existing PostgreSQL format; no
    // re-encryption, migration or change to key material is needed.
    internal static byte[] AssociatedData(Guid matchId, ulong round, string commitment)
    {
        if (matchId == Guid.Empty || round == 0 || round > (ulong)long.MaxValue || !IsCanonicalCommitment(commitment))
            throw new GameRuleException("Invalid round proof context");
        return Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"HOKM-E04-PROOF-v1\0{matchId:N}:{round}:{commitment}"));
    }

    private static bool IsCanonicalCommitment(string? commitment) =>
        commitment is { Length: 64 } && commitment.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void ValidateProofMetadata(string algorithm, int cut)
    {
        if (algorithm != E04Shuffle.AlgorithmId || cut is < 1 or > 51)
            throw new GameRuleException("Invalid round proof metadata");
    }

    internal static void ValidateEncryptedEnvelope(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag)
    {
        if (nonce.Length != 12 || ciphertext.Length != 48 || tag.Length != 16)
            throw new GameRuleException("Invalid encrypted round envelope");
    }

    public void RegisterParticipant(Guid roomId, Guid accountId, int seat, string rulesetVersion)
    {
        if (IsRankedWorker) throw new GameRuleException("Ranked roster is immutable after start");
        if (roomId == Guid.Empty || accountId == Guid.Empty || seat is < 0 or > 3 ||
            rulesetVersion != ClassicRules.ImmutableId) throw new GameRuleException("Invalid match participant");
        using var c = new NpgsqlConnection(_connectionString);
        c.Open();
        using var tx = c.BeginTransaction();
        bool created = InsertMatch(c, tx, roomId, rulesetVersion);
        using (var guard = new NpgsqlCommand("""
            SELECT id FROM recorded_matches WHERE id=@match AND game_mode=@mode AND ruleset_version=@ruleset FOR UPDATE
            """, c, tx))
        {
            guard.Parameters.AddWithValue("match", roomId);
            guard.Parameters.AddWithValue("mode", _mode);
            guard.Parameters.AddWithValue("ruleset", rulesetVersion);
            if (guard.ExecuteScalar() == null) throw new GameRuleException("Invalid durable match identity");
        }
        ActorFence?.AuthorizeWrite(c, tx, roomId, initializing: created && seat == 0);
        using (var participant = new NpgsqlCommand("""
            INSERT INTO match_participants(match_id,account_id,seat) VALUES (@match,@account,@seat)
            ON CONFLICT(match_id,seat) DO UPDATE SET account_id=EXCLUDED.account_id
            WHERE match_participants.account_id=EXCLUDED.account_id
            """, c, tx))
        {
            participant.Parameters.AddWithValue("match", roomId);
            participant.Parameters.AddWithValue("account", accountId);
            participant.Parameters.AddWithValue("seat", (short)seat);
            if (participant.ExecuteNonQuery() != 1) throw new GameRuleException("Match seat already belongs to another account");
        }
        tx.Commit();
    }

    private bool InsertMatch(NpgsqlConnection c, NpgsqlTransaction tx, Guid roomId, string ruleset,
        DateTimeOffset? startedAt = null)
    {
        using var match = new NpgsqlCommand("""
            INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at)
            VALUES (@id,@ruleset,@mode,COALESCE(@startedAt,now())) ON CONFLICT(id) DO NOTHING
            """, c, tx);
        match.Parameters.AddWithValue("id", roomId);
        match.Parameters.AddWithValue("ruleset", ruleset);
        match.Parameters.AddWithValue("mode", _mode);
        match.Parameters.Add("startedAt", NpgsqlDbType.TimestampTz).Value = (object?)startedAt ?? DBNull.Value;
        return match.ExecuteNonQuery() == 1;
    }

    internal static byte[] PendingAssociatedData(RoomCheckpointV1 checkpoint, string commitment)
    {
        if (checkpoint.MatchId == Guid.Empty || checkpoint.PendingRound is not > 0 ||
            checkpoint.StateVersion < 0 || !checkpoint.RequiresCut || !IsCanonicalCommitment(commitment))
            throw new GameRuleException("Invalid pending proof context");
        return Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"HOKM-E04-PENDING-v1\0{checkpoint.MatchId:N}:{checkpoint.PendingRound}:{checkpoint.StateVersion}:{commitment}"));
    }

    public void SaveCheckpoint(RoomCheckpointV1 checkpoint) => SaveCheckpoint(checkpoint, null);

    public void SaveCheckpoint(RoomCheckpointV1 checkpoint, E04Round? pendingCut)
    {
        ValidateCheckpoint(checkpoint, pendingCut);
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var tx = c.BeginTransaction();
        PrepareCheckpointWrite(c, tx, checkpoint, checkpoint.StateVersion);
        SaveCheckpoint(c, tx, checkpoint, pendingCut);
        tx.Commit();
    }

    // At cursor zero the roster may grow. Commit the new seat and the snapshot of
    // that roster together so recovery never observes a partially joined room.
    private void PrepareCheckpointWrite(NpgsqlConnection c, NpgsqlTransaction tx, RoomCheckpointV1 checkpoint,
        long version)
    {
        bool created = !IsRankedWorker && version == 0 && InsertMatch(c, tx, checkpoint.MatchId, ClassicRules.ImmutableId);
        LockVersion(c, tx, checkpoint.MatchId, ClassicRules.ImmutableId, version);
        ActorFence?.AuthorizeWrite(c, tx, checkpoint.MatchId, initializing: created);
        if (version != 0 || IsRankedWorker) return;

        using var seats = new NpgsqlCommand("""
            INSERT INTO match_participants(match_id,account_id,seat)
            SELECT @id,roster.account_id,roster.seat
            FROM (VALUES (0::SMALLINT,@seat0),(1::SMALLINT,@seat1),
                         (2::SMALLINT,@seat2),(3::SMALLINT,@seat3)) AS roster(seat,account_id)
            WHERE roster.account_id IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM match_participants p WHERE p.match_id=@id AND p.seat=roster.seat
            )
            """, c, tx);
        seats.Parameters.AddWithValue("id", checkpoint.MatchId);
        BindSeats(seats, checkpoint);
        seats.ExecuteNonQuery();
    }

    private void ValidateCheckpoint(RoomCheckpointV1 checkpoint, E04Round? pendingCut)
    {
        if (checkpoint.MatchId == Guid.Empty || checkpoint.Seats.Length != 4 ||
            checkpoint.Seats[0] == null || checkpoint.StateVersion < 0 ||
            checkpoint.Seats.Contains(Guid.Empty) ||
            checkpoint.Seats.Where(seat => seat.HasValue).Distinct().Count() != checkpoint.Seats.Count(seat => seat.HasValue) ||
            (checkpoint.GameMode == "practice" && checkpoint.Seats.Skip(1).Any(seat => seat.HasValue)) ||
            (checkpoint.GameMode == "ranked" && (!checkpoint.RequiresCut || checkpoint.Seats.Any(seat=>!seat.HasValue))) ||
            (checkpoint.GameMode == "free" && (checkpoint.StateVersion != 0 || pendingCut != null) &&
                checkpoint.Seats.Any(seat => !seat.HasValue)) ||
            checkpoint.TurnDeadline.Offset != TimeSpan.Zero || checkpoint.TurnDeadline == default ||
            checkpoint.InviteCode.Length != 8 || checkpoint.GameMode != _mode ||
            checkpoint.PracticeDifficulty < HokmBot.Beginner || checkpoint.PracticeDifficulty > HokmBot.Hard ||
            (checkpoint.GameMode != "practice" && checkpoint.PracticeDifficulty != HokmBot.Intermediate) ||
            (pendingCut == null) != (checkpoint.PendingRound == null) ||
            (pendingCut != null && (!checkpoint.RequiresCut || pendingCut.MatchId != checkpoint.MatchId ||
                                    (long)pendingCut.RoundNumber != checkpoint.PendingRound)))
            throw new GameRuleException("Invalid room checkpoint envelope");
    }

    // The start authority owns the same transaction as the allocation, roster,
    // start receipt and frozen Focus. No new ranked match is made by checkpoints.
    internal void SaveRankedStartCheckpoint(NpgsqlConnection c,NpgsqlTransaction tx,RoomCheckpointV1 checkpoint,E04Round pending)
    {
        if(!IsRankedWorker||checkpoint.StateVersion!=0||checkpoint.PendingRound!=1)throw new GameRuleException("Invalid ranked start checkpoint");
        ValidateCheckpoint(checkpoint,pending);
        LockVersion(c,tx,checkpoint.MatchId,ClassicRules.ImmutableId,0);
        SaveCheckpoint(c,tx,checkpoint,pending);
    }

    private static void BindSeats(NpgsqlCommand cmd, RoomCheckpointV1 checkpoint)
    {
        for (var seat = 0; seat < 4; seat++)
            cmd.Parameters.Add("seat" + seat, NpgsqlDbType.Uuid).Value =
                (object?)checkpoint.Seats[seat] ?? DBNull.Value;
    }

    private void SaveCheckpoint(NpgsqlConnection c, NpgsqlTransaction tx, RoomCheckpointV1 checkpoint,
        E04Round? pendingCut)
    {
        using var cmd = new NpgsqlCommand("""
            INSERT INTO match_room_checkpoints_v1(match_id,state_version,invite_code,game_mode,
                requires_cut,seat0,seat1,seat2,seat3,turn_deadline,
                pending_round,pending_commitment,pending_nonce,pending_ciphertext,pending_tag,sealed_cut_capable,practice_difficulty)
            SELECT m.id,@version,@code,@mode,@cut,@seat0,@seat1,@seat2,@seat3,@deadline,
                @pendingRound,@pendingCommitment,@pendingNonce,@pendingCipher,@pendingTag,true,@difficulty
            FROM recorded_matches m WHERE m.id=@id AND m.audit_sequence=@version AND m.game_mode=@mode
              AND NOT EXISTS (
                SELECT 1 FROM (VALUES (0,@seat0),(1,@seat1),(2,@seat2),(3,@seat3)) AS roster(seat,account_id)
                LEFT JOIN match_participants p ON p.match_id=m.id AND p.seat=roster.seat
                WHERE roster.account_id IS DISTINCT FROM p.account_id
              )
            ON CONFLICT(match_id) DO UPDATE SET state_version=EXCLUDED.state_version,
                invite_code=EXCLUDED.invite_code,game_mode=EXCLUDED.game_mode,
                requires_cut=EXCLUDED.requires_cut,seat0=EXCLUDED.seat0,seat1=EXCLUDED.seat1,
                seat2=EXCLUDED.seat2,seat3=EXCLUDED.seat3,turn_deadline=EXCLUDED.turn_deadline,
                pending_round=EXCLUDED.pending_round,pending_commitment=EXCLUDED.pending_commitment,
                pending_nonce=EXCLUDED.pending_nonce,pending_ciphertext=EXCLUDED.pending_ciphertext,
                pending_tag=EXCLUDED.pending_tag,
                sealed_cut_capable=true,
                updated_at=now()
            WHERE match_room_checkpoints_v1.state_version<=EXCLUDED.state_version
              AND match_room_checkpoints_v1.invite_code=EXCLUDED.invite_code
              AND match_room_checkpoints_v1.game_mode=EXCLUDED.game_mode
              AND match_room_checkpoints_v1.requires_cut=EXCLUDED.requires_cut
              AND match_room_checkpoints_v1.practice_difficulty=EXCLUDED.practice_difficulty
              AND (match_room_checkpoints_v1.state_version<EXCLUDED.state_version
                OR (match_room_checkpoints_v1.pending_round IS NULL AND EXCLUDED.pending_round IS NOT NULL)
                OR (match_room_checkpoints_v1.pending_round IS NOT DISTINCT FROM EXCLUDED.pending_round
                  AND match_room_checkpoints_v1.pending_commitment IS NOT DISTINCT FROM EXCLUDED.pending_commitment
                  AND match_room_checkpoints_v1.turn_deadline=EXCLUDED.turn_deadline))
            RETURNING state_version
            """, c, tx);
        cmd.Parameters.AddWithValue("id", checkpoint.MatchId);
        cmd.Parameters.AddWithValue("version", checkpoint.StateVersion);
        cmd.Parameters.AddWithValue("code", checkpoint.InviteCode);
        cmd.Parameters.AddWithValue("mode", checkpoint.GameMode);
        cmd.Parameters.AddWithValue("cut", checkpoint.RequiresCut);
        cmd.Parameters.AddWithValue("difficulty", checkpoint.PracticeDifficulty);
        BindSeats(cmd, checkpoint);
        cmd.Parameters.AddWithValue("deadline", checkpoint.TurnDeadline);
        byte[]? nonce = null, cipher = null, tag = null;
        if (pendingCut != null)
        {
            nonce = RandomNumberGenerator.GetBytes(12); cipher = new byte[48]; tag = new byte[16];
            var plaintext = new byte[48];
            try
            {
                Buffer.BlockCopy(pendingCut.Seed, 0, plaintext, 0, 32);
                Buffer.BlockCopy(pendingCut.Nonce, 0, plaintext, 32, 16);
                using var aes = new AesGcm(_key, 16);
                aes.Encrypt(nonce, plaintext, cipher, tag, PendingAssociatedData(checkpoint, pendingCut.CommitmentHex));
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        cmd.Parameters.Add("pendingRound", NpgsqlDbType.Bigint).Value = (object?)checkpoint.PendingRound ?? DBNull.Value;
        cmd.Parameters.Add("pendingCommitment", NpgsqlDbType.Text).Value = (object?)pendingCut?.CommitmentHex ?? DBNull.Value;
        cmd.Parameters.Add("pendingNonce", NpgsqlDbType.Bytea).Value = (object?)nonce ?? DBNull.Value;
        cmd.Parameters.Add("pendingCipher", NpgsqlDbType.Bytea).Value = (object?)cipher ?? DBNull.Value;
        cmd.Parameters.Add("pendingTag", NpgsqlDbType.Bytea).Value = (object?)tag ?? DBNull.Value;
        if (cmd.ExecuteScalar() is not long version || version != checkpoint.StateVersion)
            throw new GameRuleException("Stale durable room checkpoint");
    }

    // Internal startup inventory only. All candidates still require a complete,
    // independently verified replay at exactly the checkpointed sequence.
    internal IReadOnlyList<RoomCheckpointV1> LoadCheckpoints()
    {
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var cmd = new NpgsqlCommand(CheckpointSelection + " ORDER BY cp.updated_at,cp.match_id", c);
        cmd.Parameters.AddWithValue("mode", _mode);
        using var reader = cmd.ExecuteReader();
        var result = new List<RoomCheckpointV1>();
        while (reader.Read()) result.Add(ReadCheckpoint(reader));
        return result;
    }

    private const string CheckpointSelection = """
            SELECT cp.match_id,cp.state_version,cp.invite_code,cp.game_mode,cp.requires_cut,
                   cp.seat0,cp.seat1,cp.seat2,cp.seat3,cp.turn_deadline,cp.pending_round,cp.sealed_cut_capable,cp.practice_difficulty
            FROM match_room_checkpoints_v1 cp
            JOIN recorded_matches m ON m.id=cp.match_id
            WHERE cp.game_mode=@mode AND m.game_mode=cp.game_mode
              AND m.audit_sequence=cp.state_version
              AND (cp.game_mode<>'ranked' OR EXISTS(SELECT 1 FROM ranked_match_starts_v1 s
                JOIN ranked_session_allocations_v1 a ON a.candidate_id=s.candidate_id AND a.state='started'
                WHERE s.match_id=cp.match_id))
              AND NOT EXISTS (
                SELECT 1 FROM (VALUES (0,cp.seat0),(1,cp.seat1),(2,cp.seat2),(3,cp.seat3)) AS roster(seat,account_id)
                LEFT JOIN match_participants p ON p.match_id=cp.match_id AND p.seat=roster.seat
                WHERE roster.account_id IS DISTINCT FROM p.account_id
              )
            """;

    private static RoomCheckpointV1 ReadCheckpoint(NpgsqlDataReader reader)
    {
        var seats = new Guid?[4];
        for (var i = 0; i < 4; i++) seats[i] = reader.IsDBNull(5 + i) ? null : reader.GetGuid(5 + i);
        return new RoomCheckpointV1(reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2),
            reader.GetString(3), reader.GetBoolean(4), seats, reader.GetFieldValue<DateTimeOffset>(9),
            reader.IsDBNull(10) ? null : reader.GetInt64(10), reader.GetBoolean(11), reader.GetInt32(12));
    }

    // Inventory is only a hint. Fetch roster, latest sequence, events, encrypted
    // proofs and optional pending Cut from one consistent recovery snapshot.
    internal (RoomCheckpointV1 Checkpoint, ReplayBundleV1 Bundle, E04Round? Pending)? LoadRecovery(Guid matchId)
    {
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var tx = c.BeginTransaction(IsolationLevel.RepeatableRead);
        RoomCheckpointV1 checkpoint;
        using (var cmd = new NpgsqlCommand(CheckpointSelection + " AND cp.match_id=@id", c, tx))
        {
            cmd.Parameters.AddWithValue("mode", _mode);
            cmd.Parameters.AddWithValue("id", matchId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            checkpoint = ReadCheckpoint(reader);
        }
        ReplayBundleV1? bundle = null;
        E04Round? pending = null;
        try
        {
            bundle = LoadReplay(c, tx, matchId);
            if (bundle.AuditSequence != checkpoint.StateVersion)
                throw new GameRuleException("Recovery checkpoint version mismatch");
            pending = LoadPendingCut(c, tx, checkpoint, bundle.Ruleset);
            if(IsRankedWorker)
            {
                using var proof=new NpgsqlCommand("SELECT first_commitment FROM ranked_match_starts_v1 WHERE match_id=@id",c,tx);
                proof.Parameters.AddWithValue("id",matchId);
                var expected=proof.ExecuteScalar() as string;
                var actual=checkpoint.PendingRound==1?pending?.CommitmentHex:bundle.Rounds.FirstOrDefault(x=>x.Round==1)?.Commitment;
                if(expected==null||actual!=expected)throw new GameRuleException("Ranked first-round start commitment mismatch");
            }
            tx.Commit();
            return (checkpoint, bundle, pending);
        }
        catch
        {
            pending?.Dispose(); bundle?.Dispose();
            throw;
        }
    }

    // Only startup authority gets the sealed pending seed; no HTTP DTO uses it.
    internal E04Round? LoadPendingCut(RoomCheckpointV1 checkpoint, string ruleset)
    {
        if (checkpoint.PendingRound == null) return null;
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        return LoadPendingCut(c, null, checkpoint, ruleset);
    }

    private E04Round? LoadPendingCut(NpgsqlConnection c, NpgsqlTransaction? tx,
        RoomCheckpointV1 checkpoint, string ruleset)
    {
        if (checkpoint.PendingRound == null) return null;
        using var cmd = new NpgsqlCommand("""
            SELECT pending_commitment,pending_nonce,pending_ciphertext,pending_tag FROM match_room_checkpoints_v1
            WHERE match_id=@id AND state_version=@version AND pending_round=@round
            """, c, tx);
        cmd.Parameters.AddWithValue("id", checkpoint.MatchId);
        cmd.Parameters.AddWithValue("version", checkpoint.StateVersion);
        cmd.Parameters.AddWithValue("round", checkpoint.PendingRound.Value);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new GameRuleException("Pending cut checkpoint missing");
        string commitment = reader.GetString(0).Trim();
        var aad = PendingAssociatedData(checkpoint, commitment);
        var encryptedNonce = reader.GetFieldValue<byte[]>(1);
        var ciphertext = reader.GetFieldValue<byte[]>(2);
        var tag = reader.GetFieldValue<byte[]>(3);
        ValidateEncryptedEnvelope(encryptedNonce, ciphertext, tag);
        var plaintext = new byte[48]; var seed = new byte[32]; var nonce = new byte[16];
        try
        {
            using (var aes = new AesGcm(_key, 16))
                aes.Decrypt(encryptedNonce, ciphertext, tag, plaintext, aad);
            Buffer.BlockCopy(plaintext, 0, seed, 0, 32);
            Buffer.BlockCopy(plaintext, 32, nonce, 0, 16);
            var pending = E04Shuffle.Create(checkpoint.MatchId, checked((ulong)checkpoint.PendingRound.Value),
                ruleset, seed, nonce);
            if (pending.CommitmentHex == commitment) return pending;
            pending.Dispose(); throw new GameRuleException("Pending cut commitment mismatch");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext); CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(nonce);
        }
    }

    public void Append(Guid roomId, CommandV1 command, int? publicValue, E04Round? preparedRound,
        RoundOutcomeV1? outcome)
    {
        if (roomId == Guid.Empty) throw new GameRuleException("Missing match ID");
        using var connection = new NpgsqlConnection(_connectionString);
        connection.Open();
        using var tx = connection.BeginTransaction();
        Append(connection, tx, roomId, command, publicValue, preparedRound, outcome);
        tx.Commit();
    }

    public void AppendTransition(Guid roomId, IReadOnlyList<TransitionEventV1> events, RoomCheckpointV1 checkpoint,
        E04Round? pendingCut = null)
    {
        ValidateCheckpoint(checkpoint, pendingCut);
        if (events.Count == 0 || checkpoint.MatchId != roomId ||
            checkpoint.StateVersion != events[^1].Command.Sequence)
            throw new GameRuleException("Invalid durable transition");
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var tx = c.BeginTransaction();
        if (events[0].Command.StateVersion == 0) PrepareCheckpointWrite(c, tx, checkpoint, 0);
        foreach (var e in events) Append(c, tx, roomId, e.Command, e.PublicValue, e.PreparedRound, e.Outcome,
            createMatch: false);
        SaveCheckpoint(c, tx, checkpoint, pendingCut);
        tx.Commit();
    }

    private void LockVersion(NpgsqlConnection c, NpgsqlTransaction tx, Guid roomId, string ruleset, long expected)
    {
        using var guard = new NpgsqlCommand("""
            SELECT audit_sequence FROM recorded_matches
            WHERE id=@id AND game_mode=@mode AND ruleset_version=@ruleset AND (game_mode<>'ranked' OR ended_at IS NULL) FOR UPDATE
            """, c, tx);
        guard.Parameters.AddWithValue("id", roomId);
        guard.Parameters.AddWithValue("mode", _mode);
        guard.Parameters.AddWithValue("ruleset", ruleset);
        if (guard.ExecuteScalar() is not long version || version != expected)
            throw new GameRuleException("Stale or missing durable match version");
        if(IsRankedWorker)
        {
            using var start=new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM ranked_match_starts_v1 s JOIN ranked_session_allocations_v1 a ON a.candidate_id=s.candidate_id
                    WHERE s.match_id=@id AND a.state='started')
                """,c,tx);start.Parameters.AddWithValue("id",roomId);
            if(start.ExecuteScalar() is not true)throw new GameRuleException("Ranked worker start receipt missing");
        }
    }

    private void Append(NpgsqlConnection connection, NpgsqlTransaction tx, Guid roomId,
        CommandV1 command, int? publicValue, E04Round? preparedRound, RoundOutcomeV1? outcome,
        bool createMatch = true)
    {
        if (command.Kind == "round-started" &&
            (preparedRound == null || publicValue != (int)preparedRound.RoundNumber))
            throw new GameRuleException("A round event requires a prepared proof");
        if (!IsRankedWorker && createMatch && (command.Kind is "round-started" or "cut-selected" or "cut-fallback"))
            InsertMatch(connection, tx, roomId, command.RulesetVersion, command.Timestamp);
        if (command.Sequence != command.StateVersion + 1)
            throw new GameRuleException("Out of sequence durable command");
        LockVersion(connection, tx, roomId, command.RulesetVersion, command.StateVersion);
        ActorFence?.AuthorizeWrite(connection, tx, roomId);
        var chainState = PrepareChain(connection, tx, roomId, command.StateVersion);
        DateTimeOffset committedTimestamp;
        using (var insert = new NpgsqlCommand("""
            INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value)
            VALUES (@id,@sequence,@action,@seat,@ruleset,@at,@version,@kind,@value)
            RETURNING happened_at
            """, connection, tx))
        {
            insert.Parameters.AddWithValue("id", roomId);
            insert.Parameters.AddWithValue("sequence", command.Sequence);
            insert.Parameters.AddWithValue("action", command.ActionId);
            insert.Parameters.AddWithValue("seat", (short)command.ActorSeat);
            insert.Parameters.AddWithValue("ruleset", command.RulesetVersion);
            insert.Parameters.AddWithValue("at", command.Timestamp);
            insert.Parameters.AddWithValue("version", command.Sequence);
            insert.Parameters.AddWithValue("kind", command.Kind);
            insert.Parameters.Add("value", NpgsqlDbType.Integer).Value = (object?)publicValue ?? DBNull.Value;
            using var reader = insert.ExecuteReader();
            if (!reader.Read()) throw new GameRuleException("Missing durable event timestamp");
            committedTimestamp = reader.GetFieldValue<DateTimeOffset>(0);
        }
        AppendChain(connection, tx, roomId, chainState, new MatchEventV1(command.Sequence,
            command.ActionId, command.ActorSeat, command.RulesetVersion, committedTimestamp,
            command.Sequence, command.Kind, publicValue));
        if (command.Kind is "cut-selected" or "cut-fallback")
        {
            using var insertCut = new NpgsqlCommand("""
                INSERT INTO round_cut_actions_v1(match_id,round_number,action_id,kind,actor_seat,cut_index,state_version,happened_at)
                SELECT @id,1+count(*),@action,@kind,@seat,@cut,@version,@at
                FROM match_events_v1 WHERE match_id=@id AND kind='round-started'
                """, connection, tx);
            insertCut.Parameters.AddWithValue("id", roomId);
            insertCut.Parameters.AddWithValue("action", command.ActionId);
            insertCut.Parameters.AddWithValue("kind", command.Kind);
            insertCut.Parameters.AddWithValue("seat", (short)command.ActorSeat);
            insertCut.Parameters.AddWithValue("cut", checked((short)(publicValue ?? throw new GameRuleException("Cut index missing"))));
            insertCut.Parameters.AddWithValue("version", command.Sequence);
            insertCut.Parameters.AddWithValue("at", command.Timestamp);
            insertCut.ExecuteNonQuery();
        }
        if (preparedRound != null) StoreProof(connection, tx, roomId, preparedRound);
        if (outcome != null) AwardClosedRound(connection, tx, roomId, command, outcome);
        using (var update = new NpgsqlCommand(
            "UPDATE recorded_matches SET audit_sequence=@version WHERE id=@id", connection, tx))
        {
            update.Parameters.AddWithValue("id", roomId);
            update.Parameters.AddWithValue("version", command.Sequence);
            update.ExecuteNonQuery();
        }
    }

    // A locally stored chain detects inconsistent events/links/head. It is
    // NOT independent attestation against a database administrator.
    private sealed record ChainHead(long Origin, string OriginHash, long Version,
        long StartedRound, long LastRound, string LastHash);
    private static string Digest(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static List<MatchEventV1> ReadEvents(NpgsqlConnection c, NpgsqlTransaction tx, Guid matchId)
    {
        var events = new List<MatchEventV1>();
        using var cmd = new NpgsqlCommand("""
            SELECT sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind,public_value
            FROM match_events_v1 WHERE match_id=@id ORDER BY sequence
            """, c, tx);
        cmd.Parameters.AddWithValue("id", matchId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (events.Count >= 100000) throw new GameRuleException("Durable event stream exceeds supported bound");
            events.Add(new MatchEventV1(reader.GetInt64(0), reader.GetGuid(1), reader.GetInt16(2),
                reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4), reader.GetInt64(5),
                reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetInt32(7)));
        }
        return events;
    }

    private static ChainHead? ReadChainHead(NpgsqlConnection c, NpgsqlTransaction tx, Guid matchId)
    {
        using var cmd = new NpgsqlCommand("""
            SELECT origin_sequence,origin_hash,state_version,started_round,last_round,last_hash
            FROM match_event_chain_heads_v1 WHERE match_id=@id
            """, c, tx);
        cmd.Parameters.AddWithValue("id", matchId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new ChainHead(reader.GetInt64(0), Digest(reader.GetFieldValue<byte[]>(1)),
            reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
            Digest(reader.GetFieldValue<byte[]>(5))) : null;
    }

    private static (ChainHead Head, RoundEventHashLinkV1 Link) AdvanceChain(Guid matchId,
        ChainHead head, MatchEventV1 committed)
    {
        long started = head.StartedRound, round = head.LastRound;
        if (committed.Kind is "cut-selected" or "cut-fallback")
            round = checked(started + 1);
        else if (committed.Kind == "round-started")
        {
            if (committed.PublicValue is not int start || start != started + 1)
                throw new GameRuleException("Invalid durable round sequence");
            started = start; round = start;
        }
        if (round < head.LastRound || round < 1 || round > int.MaxValue ||
            round < started || round > started + 1)
            throw new GameRuleException("Invalid durable round context");
        var link = RoundEventHashChain.AppendLink(matchId, head.Version, head.LastHash, round, committed);
        return (head with { Version = committed.Sequence, StartedRound = started, LastRound = round,
            LastHash = link.EventHash }, link);
    }

    private static ChainHead GenesisHead(Guid id)
    {
        var genesis = RoundEventHashChain.GenesisDigest(id);
        return new ChainHead(0, genesis, 0, 0, 1, genesis);
    }

    private static ChainHead PrepareChain(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, long version)
    {
        // The recorded_matches row is already locked by Append. Initialize a
        // pre-migration prefix only once, as explicitly locally derived history.
        var existing = ReadChainHead(c, tx, id);
        if (existing != null)
        {
            if (existing.Version != version) throw new GameRuleException("Durable event chain version mismatch");
            return existing;
        }
        var events = ReadEvents(c, tx, id);
        if (events.Count != version) throw new GameRuleException("Incomplete legacy event prefix");
        var head = GenesisHead(id);
        foreach (var e in events) head = AdvanceChain(id, head, e).Head;
        head = head with { Origin = version, OriginHash = head.LastHash };
        using var insert = new NpgsqlCommand("""
            INSERT INTO match_event_chain_heads_v1(match_id,origin_sequence,origin_hash,state_version,started_round,last_round,last_hash)
            VALUES (@id,@origin,@originHash,@version,@started,@round,@hash)
            """, c, tx);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("origin", head.Origin);
        insert.Parameters.AddWithValue("originHash", Convert.FromHexString(head.OriginHash));
        insert.Parameters.AddWithValue("version", head.Version);
        insert.Parameters.AddWithValue("started", head.StartedRound);
        insert.Parameters.AddWithValue("round", head.LastRound);
        insert.Parameters.AddWithValue("hash", Convert.FromHexString(head.LastHash));
        insert.ExecuteNonQuery();
        return head;
    }

    private static void AppendChain(NpgsqlConnection c, NpgsqlTransaction tx, Guid id,
        ChainHead prior, MatchEventV1 committed)
    {
        var (head, link) = AdvanceChain(id, prior, committed);
        using (var insert = new NpgsqlCommand("""
            INSERT INTO match_event_chain_links_v1(match_id,sequence,round_number,prev_hash,event_hash)
            VALUES (@id,@sequence,@round,@previous,@hash)
            """, c, tx))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("sequence", link.Sequence);
            insert.Parameters.AddWithValue("round", link.RoundId);
            insert.Parameters.AddWithValue("previous", Convert.FromHexString(link.PrevHash));
            insert.Parameters.AddWithValue("hash", Convert.FromHexString(link.EventHash));
            insert.ExecuteNonQuery();
        }
        using var update = new NpgsqlCommand("""
            UPDATE match_event_chain_heads_v1 SET state_version=@version,started_round=@started,
                last_round=@round,last_hash=@hash WHERE match_id=@id AND state_version=@prior
            """, c, tx);
        update.Parameters.AddWithValue("id", id);
        update.Parameters.AddWithValue("version", head.Version);
        update.Parameters.AddWithValue("started", head.StartedRound);
        update.Parameters.AddWithValue("round", head.LastRound);
        update.Parameters.AddWithValue("hash", Convert.FromHexString(head.LastHash));
        update.Parameters.AddWithValue("prior", prior.Version);
        if (update.ExecuteNonQuery() != 1) throw new GameRuleException("Stale durable event chain");
    }

    private static void VerifyStoredChain(NpgsqlConnection c, NpgsqlTransaction tx, Guid id,
        long version, List<MatchEventV1> events)
    {
        var saved = ReadChainHead(c, tx, id);
        if (saved == null) return; // Legacy rows: replay rules still apply; no hash attestation.
        if (saved.Version != version || saved.Origin < 0 || saved.Origin > version)
            throw new GameRuleException("Incomplete durable hash chain");
        using var cmd = new NpgsqlCommand("""
            SELECT sequence,round_number,prev_hash,event_hash FROM match_event_chain_links_v1
            WHERE match_id=@id ORDER BY sequence
            """, c, tx);
        cmd.Parameters.AddWithValue("id", id);
        using var reader = cmd.ExecuteReader();
        var head = GenesisHead(id);
        if (saved.Origin == 0 && saved.OriginHash != head.LastHash)
            throw new GameRuleException("Durable chain genesis mismatch");
        foreach (var e in events)
        {
            var advanced = AdvanceChain(id, head, e);
            head = advanced.Head;
            if (e.Sequence == saved.Origin && head.LastHash != saved.OriginHash)
                throw new GameRuleException("Durable chain origin mismatch");
            if (e.Sequence <= saved.Origin) continue;
            var link = advanced.Link;
            if (!reader.Read() || reader.GetInt64(0) != link.Sequence ||
                reader.GetInt64(1) != link.RoundId ||
                Digest(reader.GetFieldValue<byte[]>(2)) != link.PrevHash ||
                Digest(reader.GetFieldValue<byte[]>(3)) != link.EventHash)
                throw new GameRuleException("Durable event hash mismatch");
        }
        if (reader.Read() || head.Version != saved.Version || head.LastHash != saved.LastHash ||
            head.StartedRound != saved.StartedRound || head.LastRound != saved.LastRound)
            throw new GameRuleException("Durable chain head mismatch");
    }

    private void AwardClosedRound(NpgsqlConnection c, NpgsqlTransaction tx, Guid matchId,
        CommandV1 close, RoundOutcomeV1 outcome)
    {
        if (close.Kind != "round-closed") throw new GameRuleException("XP requires round closure");
        using (var result = new NpgsqlCommand("""
            INSERT INTO round_results_v1(match_id,event_sequence,winning_team,eligible_seats)
            VALUES (@match,@sequence,@winner,@eligible)
            """, c, tx))
        {
            result.Parameters.AddWithValue("match", matchId);
            result.Parameters.AddWithValue("sequence", close.Sequence);
            result.Parameters.AddWithValue("winner", (short)outcome.WinningTeam);
            result.Parameters.AddWithValue("eligible", (short)outcome.EligibleSeats);
            result.ExecuteNonQuery();
        }
        if(IsRankedWorker)return; // Official adjudication owns ranked economic effects.
        int version, baseXp, winXp, modeCap, totalCap;
        DateOnly day;
        using (var policy = new NpgsqlCommand("""
            SELECT v.version,m.base_xp,m.win_xp,m.daily_mode_cap,v.daily_total_cap,
              (@at::timestamptz AT TIME ZONE v.timezone)::date
            FROM xp_policy_versions_v1 v
            JOIN xp_policy_modes_v1 m ON m.version=v.version AND m.game_mode=@mode
            WHERE v.active_from<=@at AND m.enabled
            ORDER BY v.active_from DESC LIMIT 1
            """, c, tx))
        {
            policy.Parameters.AddWithValue("at", close.Timestamp);
            policy.Parameters.AddWithValue("mode", _mode);
            using var reader = policy.ExecuteReader();
            if (!reader.Read()) return; // Ranked and unknown policy versions issue no XP.
            version = reader.GetInt32(0); baseXp = reader.GetInt32(1);
            winXp = reader.GetInt32(2); modeCap = reader.GetInt32(3);
            totalCap = reader.GetInt32(4); day = reader.GetFieldValue<DateOnly>(5);
        }
        var players = new List<(Guid AccountId,int Seat)>();
        using (var query = new NpgsqlCommand("""
            SELECT account_id,seat FROM match_participants WHERE match_id=@match
            ORDER BY account_id
            """, c, tx))
        {
            query.Parameters.AddWithValue("match", matchId);
            using var reader = query.ExecuteReader();
            while (reader.Read()) players.Add((reader.GetGuid(0),reader.GetInt16(1)));
        }
        foreach (var (accountId,seat) in players)
        {
            if ((outcome.EligibleSeats & (1 << seat)) == 0) continue;
            // Lock each profile in stable account order across simultaneous matches.
            using (var account = new NpgsqlCommand(
                "SELECT id FROM accounts WHERE id=@account FOR UPDATE", c, tx))
            {
                account.Parameters.AddWithValue("account", accountId);
                if (account.ExecuteScalar() == null) throw new InvalidOperationException("Missing match participant");
            }
            int totalUsed, modeUsed;
            using (var used = new NpgsqlCommand("""
                SELECT coalesce(sum(a.amount),0)::int,
                   coalesce(sum(a.amount) FILTER (WHERE m.game_mode=@mode),0)::int
                FROM xp_awards_v1 a JOIN recorded_matches m ON m.id=a.match_id
                WHERE a.account_id=@account AND a.policy_day=@day
                """, c, tx))
            {
                used.Parameters.AddWithValue("account", accountId);
                used.Parameters.AddWithValue("day", day);
                used.Parameters.AddWithValue("mode", _mode);
                using var reader = used.ExecuteReader();
                reader.Read(); totalUsed = reader.GetInt32(0); modeUsed = reader.GetInt32(1);
            }
            var proposed = baseXp + (seat % 2 == outcome.WinningTeam ? winXp : 0);
            var amount = Math.Min(proposed,Math.Min(totalCap-totalUsed,modeCap-modeUsed));
            if (amount <= 0) continue;
            using (var award = new NpgsqlCommand("""
                INSERT INTO xp_awards_v1(match_id,event_sequence,account_id,amount,policy_version,policy_day)
                VALUES (@match,@sequence,@account,@amount,@version,@day)
                ON CONFLICT(match_id,event_sequence,account_id) DO NOTHING
                """, c, tx))
            {
                award.Parameters.AddWithValue("match", matchId);
                award.Parameters.AddWithValue("sequence", close.Sequence);
                award.Parameters.AddWithValue("account", accountId);
                award.Parameters.AddWithValue("amount", amount);
                award.Parameters.AddWithValue("version", version);
                award.Parameters.AddWithValue("day", day);
                if (award.ExecuteNonQuery() != 1) continue;
            }
            using var increment = new NpgsqlCommand("""
                UPDATE profiles SET xp=xp+@amount,level=coalesce((
                    SELECT max(level) FROM level_thresholds_v1
                    WHERE version=@version AND cumulative_xp<=profiles.xp+@amount),1)
                WHERE account_id=@account
                """, c, tx);
            increment.Parameters.AddWithValue("amount", amount);
            increment.Parameters.AddWithValue("version", version);
            increment.Parameters.AddWithValue("account", accountId);
            if (increment.ExecuteNonQuery() != 1) throw new InvalidOperationException("Missing player progress");
        }
    }

    private void StoreProof(NpgsqlConnection c, NpgsqlTransaction tx, Guid matchId, E04Round round)
    {
        if (round.MatchId != matchId) throw new GameRuleException("Invalid round proof context");
        ValidateProofMetadata(E04Shuffle.AlgorithmId, round.CutIndex);
        var aad = AssociatedData(matchId, round.RoundNumber, round.CommitmentHex);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[48]; var tag = new byte[16];
        var plaintext = new byte[48];
        try
        {
            Buffer.BlockCopy(round.Seed, 0, plaintext, 0, 32);
            Buffer.BlockCopy(round.Nonce, 0, plaintext, 32, 16);
            using (var aes = new AesGcm(_key, 16))
                aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            using var insert = new NpgsqlCommand("""
                INSERT INTO round_proofs_v1(match_id,round_number,shuffle_algorithm_id,commitment_hex,
                    cut_index,encryption_nonce,ciphertext,auth_tag,expires_at)
                VALUES (@id,@round,@algorithm,@commitment,@cut,@nonce,@ciphertext,@tag,@expires)
                """, c, tx);
            insert.Parameters.AddWithValue("id", matchId);
            insert.Parameters.AddWithValue("round", checked((long)round.RoundNumber));
            insert.Parameters.AddWithValue("algorithm", E04Shuffle.AlgorithmId);
            insert.Parameters.AddWithValue("commitment", round.CommitmentHex);
            insert.Parameters.AddWithValue("cut", (short)round.CutIndex);
            insert.Parameters.AddWithValue("nonce", nonce);
            insert.Parameters.AddWithValue("ciphertext", ciphertext);
            insert.Parameters.AddWithValue("tag", tag);
            insert.Parameters.AddWithValue("expires", DateTimeOffset.UtcNow.AddDays(30));
            insert.ExecuteNonQuery();
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    // Consistent snapshot of the event stream and sealed secrets for internal recovery/audit.
    // Never route this operation to a public endpoint or return its bundle to a client.
    internal ReplayBundleV1 LoadReplay(Guid matchId)
    {
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var tx = c.BeginTransaction(IsolationLevel.RepeatableRead);
        var bundle = LoadReplay(c, tx, matchId);
        try { tx.Commit(); return bundle; }
        catch { bundle.Dispose(); throw; }
    }

    // Report workers can only open the exact bounded checkpoint selected by
    // the authorization query. A newer room or pending Cut is never loaded.
    internal ReplayBundleV1 LoadDecisionReplay(Guid matchId, long sequence, int sequenceBudget)
    {
        if (matchId == Guid.Empty || sequence <= 0 || sequence > sequenceBudget)
            throw new GameRuleException("Decision replay cursor out of bounds");
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var tx = c.BeginTransaction(IsolationLevel.RepeatableRead);
        using (var guard = new NpgsqlCommand("""
            SELECT 1 FROM recorded_matches m
            JOIN match_room_checkpoints_v1 cp ON cp.match_id=m.id AND cp.state_version=m.audit_sequence
            WHERE m.id=@id AND m.audit_sequence=@sequence AND m.game_mode=@mode
              AND cp.game_mode=m.game_mode AND cp.pending_round IS NULL
            """, c, tx))
        {
            guard.Parameters.AddWithValue("id", matchId);
            guard.Parameters.AddWithValue("sequence", sequence);
            guard.Parameters.AddWithValue("mode", _mode);
            if (guard.ExecuteScalar() is not int) throw new GameRuleException("Decision replay not pinned");
        }
        var bundle = LoadReplay(c, tx, matchId);
        try { tx.Commit(); return bundle; }
        catch { bundle.Dispose(); throw; }
    }

    internal ReplayBundleV1 LoadRankedTerminalReplay(NpgsqlConnection c,NpgsqlTransaction tx,Guid matchId)
    {
        if(!IsRankedWorker)throw new GameRuleException("Ranked terminal worker required");
        return LoadReplay(c,tx,matchId);
    }

    private ReplayBundleV1 LoadReplay(NpgsqlConnection c, NpgsqlTransaction tx, Guid matchId)
    {
        string ruleset; long sequence;
        using (var cmd = new NpgsqlCommand(
            "SELECT ruleset_version,audit_sequence FROM recorded_matches WHERE id=@id", c, tx))
        {
            cmd.Parameters.AddWithValue("id", matchId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new GameRuleException("Match replay not found");
            ruleset = reader.GetString(0); sequence = reader.GetInt64(1);
        }
        var events = ReadEvents(c, tx, matchId);
        if (events.Count != sequence) throw new GameRuleException("Incomplete durable event stream");
        VerifyStoredChain(c, tx, matchId, sequence, events);
        var rounds = new List<ReplayRoundSecretV1>();
        try
        {
            using (var cmd = new NpgsqlCommand("""
                SELECT round_number,shuffle_algorithm_id,commitment_hex,cut_index,
                    encryption_nonce,ciphertext,auth_tag
                FROM round_proofs_v1 WHERE match_id=@id AND expires_at>now() ORDER BY round_number
                """, c, tx))
            {
                cmd.Parameters.AddWithValue("id", matchId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var number = reader.GetInt64(0);
                    var algorithm = reader.GetString(1);
                    var commitment = reader.GetString(2).Trim();
                    var cut = reader.GetInt16(3);
                    ValidateProofMetadata(algorithm, cut);
                    if (number <= 0) throw new GameRuleException("Invalid round proof context");
                    var aad = AssociatedData(matchId, (ulong)number, commitment);
                    var encryptedNonce = reader.GetFieldValue<byte[]>(4);
                    var ciphertext = reader.GetFieldValue<byte[]>(5);
                    var tag = reader.GetFieldValue<byte[]>(6);
                    ValidateEncryptedEnvelope(encryptedNonce, ciphertext, tag);
                    var plaintext = new byte[48];
                    try
                    {
                        using (var aes = new AesGcm(_key, 16))
                            aes.Decrypt(encryptedNonce, ciphertext, tag, plaintext, aad);
                        var seed = new byte[32]; var nonce = new byte[16];
                        Buffer.BlockCopy(plaintext, 0, seed, 0, 32);
                        Buffer.BlockCopy(plaintext, 32, nonce, 0, 16);
                        rounds.Add(new ReplayRoundSecretV1(number, seed, nonce, commitment, cut, algorithm));
                    }
                    finally { CryptographicOperations.ZeroMemory(plaintext); }
                }
            }
            return new ReplayBundleV1(matchId, ruleset, sequence, events, rounds);
        }
        catch { foreach (var round in rounds) round.Dispose(); throw; }
    }

}
