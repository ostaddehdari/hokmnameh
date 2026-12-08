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

    public PostgresMatchStore(string connectionString, string keyBase64, string mode)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ArgumentException("PostgreSQL required");
        byte[] key;
        try { key = Convert.FromBase64String(keyBase64); }
        catch (FormatException e) { throw new ArgumentException("Invalid audit encryption key", e); }
        if (key.Length != 32) throw new ArgumentException("Audit encryption key must be 32 bytes");
        if (mode != "free" && mode != "practice") throw new ArgumentException("Invalid mode");
        _connectionString = connectionString; _key = key; _mode = mode;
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
        if (roomId == Guid.Empty || accountId == Guid.Empty || seat is < 0 or > 3 ||
            rulesetVersion != ClassicRules.ImmutableId) throw new GameRuleException("Invalid match participant");
        using var c = new NpgsqlConnection(_connectionString);
        c.Open();
        using var tx = c.BeginTransaction();
        using (var match = new NpgsqlCommand("""
            INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at)
            VALUES (@match,@ruleset,@mode,now()) ON CONFLICT(id) DO NOTHING
            """, c, tx))
        {
            match.Parameters.AddWithValue("match", roomId);
            match.Parameters.AddWithValue("ruleset", rulesetVersion);
            match.Parameters.AddWithValue("mode", _mode);
            match.ExecuteNonQuery();
        }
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
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        SaveCheckpoint(c, null, checkpoint, pendingCut);
    }

    private void SaveCheckpoint(NpgsqlConnection c, NpgsqlTransaction? tx, RoomCheckpointV1 checkpoint,
        E04Round? pendingCut)
    {
        if (checkpoint.MatchId == Guid.Empty || checkpoint.Seats.Length != 4 ||
            checkpoint.Seats[0] == null || checkpoint.StateVersion < 0 ||
            checkpoint.TurnDeadline.Offset != TimeSpan.Zero || checkpoint.TurnDeadline == default ||
            checkpoint.InviteCode.Length != 8 || checkpoint.GameMode != _mode ||
            checkpoint.PracticeDifficulty < HokmBot.Beginner || checkpoint.PracticeDifficulty > HokmBot.Hard ||
            (checkpoint.GameMode != "practice" && checkpoint.PracticeDifficulty != HokmBot.Intermediate) ||
            (pendingCut == null) != (checkpoint.PendingRound == null) ||
            (pendingCut != null && (!checkpoint.RequiresCut || pendingCut.MatchId != checkpoint.MatchId ||
                                    (long)pendingCut.RoundNumber != checkpoint.PendingRound)))
            throw new GameRuleException("Invalid room checkpoint envelope");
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
            RETURNING state_version
            """, c, tx);
        cmd.Parameters.AddWithValue("id", checkpoint.MatchId);
        cmd.Parameters.AddWithValue("version", checkpoint.StateVersion);
        cmd.Parameters.AddWithValue("code", checkpoint.InviteCode);
        cmd.Parameters.AddWithValue("mode", checkpoint.GameMode);
        cmd.Parameters.AddWithValue("cut", checkpoint.RequiresCut);
        cmd.Parameters.AddWithValue("difficulty", checkpoint.PracticeDifficulty);
        for (var seat = 0; seat < 4; seat++)
            cmd.Parameters.Add("seat" + seat, NpgsqlDbType.Uuid).Value =
                (object?)checkpoint.Seats[seat] ?? DBNull.Value;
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
        using var cmd = new NpgsqlCommand("""
            SELECT cp.match_id,cp.state_version,cp.invite_code,cp.game_mode,cp.requires_cut,
                   cp.seat0,cp.seat1,cp.seat2,cp.seat3,cp.turn_deadline,cp.pending_round,cp.sealed_cut_capable,cp.practice_difficulty
            FROM match_room_checkpoints_v1 cp
            JOIN recorded_matches m ON m.id=cp.match_id
            WHERE cp.game_mode=@mode AND m.game_mode=cp.game_mode
              AND m.audit_sequence=cp.state_version
              AND NOT EXISTS (
                SELECT 1 FROM (VALUES (0,cp.seat0),(1,cp.seat1),(2,cp.seat2),(3,cp.seat3)) AS roster(seat,account_id)
                LEFT JOIN match_participants p ON p.match_id=cp.match_id AND p.seat=roster.seat
                WHERE roster.account_id IS DISTINCT FROM p.account_id
              )
            ORDER BY cp.updated_at,cp.match_id
            """, c);
        cmd.Parameters.AddWithValue("mode", _mode);
        using var reader = cmd.ExecuteReader();
        var result = new List<RoomCheckpointV1>();
        while (reader.Read())
        {
            var seats = new Guid?[4];
            for (var i = 0; i < 4; i++) seats[i] = reader.IsDBNull(5 + i) ? null : reader.GetGuid(5 + i);
            result.Add(new RoomCheckpointV1(reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), reader.GetBoolean(4), seats, reader.GetFieldValue<DateTimeOffset>(9),
                reader.IsDBNull(10) ? null : reader.GetInt64(10), reader.GetBoolean(11), reader.GetInt32(12)));
        }
        return result;
    }

    // Only startup authority gets the sealed pending seed; no HTTP DTO uses it.
    internal E04Round? LoadPendingCut(RoomCheckpointV1 checkpoint, string ruleset)
    {
        if (checkpoint.PendingRound == null) return null;
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var cmd = new NpgsqlCommand("""
            SELECT pending_commitment,pending_nonce,pending_ciphertext,pending_tag FROM match_room_checkpoints_v1
            WHERE match_id=@id AND state_version=@version AND pending_round=@round
            """, c);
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
        if (events.Count == 0 || checkpoint.MatchId != roomId ||
            (pendingCut == null) != (checkpoint.PendingRound == null) ||
            checkpoint.StateVersion != events[^1].Command.Sequence)
            throw new GameRuleException("Invalid durable transition");
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var tx = c.BeginTransaction();
        foreach (var e in events) Append(c, tx, roomId, e.Command, e.PublicValue, e.PreparedRound, e.Outcome);
        SaveCheckpoint(c, tx, checkpoint, pendingCut);
        tx.Commit();
    }

    private void Append(NpgsqlConnection connection, NpgsqlTransaction tx, Guid roomId,
        CommandV1 command, int? publicValue, E04Round? preparedRound, RoundOutcomeV1? outcome)
    {
        if (command.Kind is "round-started" or "cut-selected" or "cut-fallback")
        {
            if (command.Kind == "round-started" &&
                (preparedRound == null || publicValue != (int)preparedRound.RoundNumber))
                throw new GameRuleException("A round event requires a prepared proof");
            using var create = new NpgsqlCommand("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at)
                VALUES (@id,@ruleset,@mode,@at) ON CONFLICT(id) DO NOTHING
                """, connection, tx);
            create.Parameters.AddWithValue("id", roomId);
            create.Parameters.AddWithValue("ruleset", command.RulesetVersion);
            create.Parameters.AddWithValue("mode", _mode);
            create.Parameters.AddWithValue("at", command.Timestamp);
            create.ExecuteNonQuery();
        }
        using (var lockVersion = new NpgsqlCommand(
            "SELECT audit_sequence FROM recorded_matches WHERE id=@id FOR UPDATE", connection, tx))
        {
            lockVersion.Parameters.AddWithValue("id", roomId);
            var version = lockVersion.ExecuteScalar();
            if (version == null || (long)version != command.StateVersion ||
                command.Sequence != command.StateVersion + 1)
                throw new GameRuleException("Stale or missing durable match version");
        }
        using (var insert = new NpgsqlCommand("""
            INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value)
            VALUES (@id,@sequence,@action,@seat,@ruleset,@at,@version,@kind,@value)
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
            insert.ExecuteNonQuery();
        }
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
        string ruleset; long sequence;
        using (var cmd = new NpgsqlCommand(
            "SELECT ruleset_version,audit_sequence FROM recorded_matches WHERE id=@id", c, tx))
        {
            cmd.Parameters.AddWithValue("id", matchId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new GameRuleException("Match replay not found");
            ruleset = reader.GetString(0); sequence = reader.GetInt64(1);
        }
        var events = new List<MatchEventV1>();
        using (var cmd = new NpgsqlCommand("""
            SELECT sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind,public_value
            FROM match_events_v1 WHERE match_id=@id ORDER BY sequence
            """, c, tx))
        {
            cmd.Parameters.AddWithValue("id", matchId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) events.Add(new MatchEventV1(reader.GetInt64(0), reader.GetGuid(1),
                reader.GetInt16(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetInt64(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetInt32(7)));
        }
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
            tx.Commit();
            return new ReplayBundleV1(matchId, ruleset, sequence, events, rounds);
        }
        catch { foreach (var round in rounds) round.Dispose(); throw; }
    }

    // Internal auditor-only operation. Never call this from a public route or live analytics.
    // A committed round-closed event proves final state was persisted before any reveal.
    internal (byte[] Seed, byte[] Nonce, string Commitment, int CutIndex) ReadClosedProof(Guid matchId, long round)
    {
        using var c = new NpgsqlConnection(_connectionString); c.Open();
        using var cmd = new NpgsqlCommand("""
            SELECT p.encryption_nonce,p.ciphertext,p.auth_tag,p.commitment_hex,p.cut_index,p.shuffle_algorithm_id
            FROM round_proofs_v1 p
            WHERE p.match_id=@id AND p.round_number=@round AND p.expires_at>now()
              AND EXISTS (SELECT 1 FROM match_events_v1 e WHERE e.match_id=p.match_id
                  AND e.kind='round-closed' AND e.public_value=@round)
            """, c);
        cmd.Parameters.AddWithValue("id", matchId); cmd.Parameters.AddWithValue("round", round);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new GameRuleException("Round proof not closed or expired");
        var nonce = reader.GetFieldValue<byte[]>(0); var ciphertext = reader.GetFieldValue<byte[]>(1);
        var tag = reader.GetFieldValue<byte[]>(2); var commitment = reader.GetString(3).Trim();
        var cut = reader.GetInt16(4);
        ValidateProofMetadata(reader.GetString(5), cut);
        ValidateEncryptedEnvelope(nonce, ciphertext, tag);
        if (round <= 0) throw new GameRuleException("Invalid round proof context");
        var aad = AssociatedData(matchId, (ulong)round, commitment);
        var plaintext = new byte[48];
        try
        {
            using (var aes = new AesGcm(_key, 16))
                aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            var seed = new byte[32]; var sourceNonce = new byte[16];
            Buffer.BlockCopy(plaintext, 0, seed, 0, 32);
            Buffer.BlockCopy(plaintext, 32, sourceNonce, 0, 16);
            return (seed, sourceNonce, commitment, cut);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}
