using System.Diagnostics;
using Hokmnameh.Core;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Hokmnameh.Api;

internal sealed class MatchActorOwnership
{
    internal const int RecoveryBatch = 12;
    internal const int RecoveryWindowHours = 24;

    private readonly Guid _workerId = Guid.NewGuid();
    internal int MaxRooms { get; }
    internal int TickConcurrency { get; }
    internal string Database { get; }
    internal Guid WorkerId => _workerId;

    private MatchActorOwnership(string database, int maxRooms, int tickConcurrency)
    {
        Database = database;
        MaxRooms = maxRooms;
        TickConcurrency = tickConcurrency;
    }

    internal static MatchActorOwnership? Configure(IConfiguration configuration, string? database)
    {
        if (!configuration.GetValue<bool>("Hokm:MatchActors:Enabled")) return null;
        if (string.IsNullOrWhiteSpace(database)) throw new InvalidOperationException("Match actor storage is required.");
        int maxRooms = configuration.GetValue<int?>("Hokm:MatchActors:MaxRooms") ?? 256;
        int concurrency = configuration.GetValue<int?>("Hokm:MatchActors:TickConcurrency") ?? 4;
        int pool = configuration.GetValue<int?>("Hokm:MatchActors:PoolSize") ?? 24;
        if (maxRooms is < 1 or > 2048 || concurrency is < 1 or > 16 ||
            pool < concurrency + 2 || pool > 128)
            throw new InvalidOperationException("Match actor limits are invalid.");
        var connection = new NpgsqlConnectionStringBuilder(database)
        {
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = pool,
            Timeout = 5,
            CommandTimeout = 8,
            ApplicationName = "hokmnameh-match-actors"
        };
        return new(connection.ConnectionString, maxRooms, concurrency);
    }

    internal MatchActorFence Bind(Guid matchId, bool allowNew) => new(this, matchId, allowNew);

    internal async Task<IReadOnlyList<(Guid MatchId, string Mode)>> CandidatesAsync(Guid? hint, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(Database);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT c.match_id,c.game_mode
            FROM match_room_checkpoints_v1 c
            JOIN recorded_matches m ON m.id=c.match_id AND m.audit_sequence=c.state_version AND m.game_mode=c.game_mode
            LEFT JOIN match_actor_leases_v1 a ON a.match_id=c.match_id
            WHERE c.updated_at>clock_timestamp()-make_interval(hours => @hours)
              AND c.game_mode IN ('free','practice')
              AND (a.match_id IS NULL OR (a.completed_at IS NULL AND
                   a.lease_expires_at<=clock_timestamp() AND a.retry_after<=clock_timestamp()))
            ORDER BY (c.match_id=@hint) DESC,c.updated_at DESC,c.match_id
            LIMIT @batch
            """, c);
        cmd.Parameters.AddWithValue("hint", hint.GetValueOrDefault());
        cmd.Parameters.AddWithValue("hours", RecoveryWindowHours);
        cmd.Parameters.AddWithValue("batch", RecoveryBatch);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<(Guid, string)>(RecoveryBatch);
        while (await reader.ReadAsync(ct)) result.Add((reader.GetGuid(0), reader.GetString(1)));
        return result;
    }

    internal async Task PruneHistoryAsync(CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(Database);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            WITH batch AS (
                SELECT match_id,epoch FROM match_actor_handoffs_v1
                WHERE observed_at<clock_timestamp()-interval '7 days'
                ORDER BY observed_at,match_id,epoch
                LIMIT 128 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM match_actor_handoffs_v1 h USING batch
            WHERE h.match_id=batch.match_id AND h.epoch=batch.epoch
            """, c);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

// A fence is bound to one in-memory actor incarnation, not merely a worker
// process. An actor whose lease expires always reloads with a new fence.
internal sealed class MatchActorFence(MatchActorOwnership settings, Guid matchId, bool allowNew)
{
    private long _epoch;
    private long _safeUntil;
    private long _renewAfter;
    private bool _ended;

    internal bool CanServe => Stopwatch.GetTimestamp() < Volatile.Read(ref _safeUntil);

    internal bool TryClaimExisting(string mode)
    {
        using var c = new NpgsqlConnection(settings.Database); c.Open();
        using var tx = c.BeginTransaction();
        if (!LockMatch(c, tx, mode, skipLocked: true)) return false;
        if (!Claim(c, tx)) return false;
        tx.Commit();
        return true;
    }

    // Most callers already hold the match row transaction lock while validating
    // metadata and sequence. Never acquire a different match lock from here.
    internal void AuthorizeWrite(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, bool initializing = false)
    {
        if (id != matchId) throw new GameRuleException("Invalid match actor boundary");
        if (_epoch == 0)
        {
            if (!allowNew || !initializing || !Claim(c, tx)) throw Lost();
        }
        else if (!CanServe || _ended) throw Lost();

        using var cmd = new NpgsqlCommand("""
            SELECT set_config('hokm.match_actor_lease', @token, true)
            """, c, tx);
        cmd.Parameters.AddWithValue("token",
            FormattableString.Invariant($"{matchId:D}:{settings.WorkerId:D}:{_epoch}"));
        cmd.ExecuteNonQuery();
    }

    internal bool RenewIfDue()
    {
        long began = Stopwatch.GetTimestamp();
        if (!CanServe) return false;
        if (_ended || began < _renewAfter) return true;
        using var c = new NpgsqlConnection(settings.Database); c.Open();
        using var tx = c.BeginTransaction();
        if (!LockMatch(c, tx)) return Invalidate();
        using var cmd = Exact(c, tx, """
            UPDATE match_actor_leases_v1 SET lease_expires_at=clock_timestamp()+interval '60 seconds'
            WHERE match_id=@match AND worker_id=@worker AND epoch=@epoch
              AND completed_at IS NULL AND lease_expires_at>clock_timestamp()
            """);
        if (cmd.ExecuteNonQuery() != 1) return Invalidate();
        tx.Commit();
        SetLocalWindow(began);
        return CanServe;
    }

    internal void Complete()
    {
        if (_ended) return;
        using var c = new NpgsqlConnection(settings.Database); c.Open();
        using var tx = c.BeginTransaction();
        if (!LockMatch(c, tx)) throw Lost();
        using var cmd = Exact(c, tx, """
            UPDATE match_actor_leases_v1 SET completed_at=clock_timestamp()
            WHERE match_id=@match AND worker_id=@worker AND epoch=@epoch
              AND completed_at IS NULL AND lease_expires_at>clock_timestamp()
            """);
        if (cmd.ExecuteNonQuery() != 1) throw Lost();
        tx.Commit();
        _ended = true;
        // Retain the terminal read-only view briefly for existing clients.
        Volatile.Write(ref _safeUntil, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 120);
    }

    internal void DeferRecovery()
    {
        if (_epoch == 0 || _ended) return;
        using var c = new NpgsqlConnection(settings.Database); c.Open();
        using var tx = c.BeginTransaction();
        if (!LockMatch(c, tx)) return;
        using var cmd = Exact(c, tx, """
            UPDATE match_actor_leases_v1
            SET retry_after=clock_timestamp()+interval '5 minutes',lease_expires_at=clock_timestamp()
            WHERE match_id=@match AND worker_id=@worker AND epoch=@epoch AND completed_at IS NULL
              AND lease_expires_at>clock_timestamp()
            """);
        cmd.ExecuteNonQuery();
        tx.Commit();
        Invalidate();
    }

    private bool Claim(NpgsqlConnection c, NpgsqlTransaction tx)
    {
        long began = Stopwatch.GetTimestamp();
        using var cmd = new NpgsqlCommand("""
            WITH stamp AS (SELECT clock_timestamp() AS now), claim AS (
                INSERT INTO match_actor_leases_v1(match_id,worker_id,epoch,acquired_at,lease_expires_at)
                SELECT @match,@worker,1,stamp.now,stamp.now+interval '60 seconds' FROM stamp
                ON CONFLICT (match_id) DO UPDATE SET
                    worker_id=EXCLUDED.worker_id, epoch=match_actor_leases_v1.epoch+1,
                    acquired_at=EXCLUDED.acquired_at, lease_expires_at=EXCLUDED.lease_expires_at
                WHERE match_actor_leases_v1.completed_at IS NULL
                  AND match_actor_leases_v1.epoch<9223372036854775807
                  AND match_actor_leases_v1.lease_expires_at<=EXCLUDED.acquired_at
                  AND match_actor_leases_v1.retry_after<=EXCLUDED.acquired_at
                RETURNING match_id,epoch,worker_id,acquired_at
            )
            INSERT INTO match_actor_handoffs_v1(match_id,epoch,worker_id,observed_at)
            SELECT match_id,epoch,worker_id,acquired_at FROM claim RETURNING epoch
            """, c, tx);
        cmd.Parameters.AddWithValue("match", matchId);
        cmd.Parameters.AddWithValue("worker", settings.WorkerId);
        if (cmd.ExecuteScalar() is not long epoch) return false;
        _epoch = epoch;
        SetLocalWindow(began);
        return CanServe;
    }

    private bool LockMatch(NpgsqlConnection c, NpgsqlTransaction tx, string? mode = null, bool skipLocked = false)
    {
        using var cmd = new NpgsqlCommand("SELECT 1 FROM recorded_matches WHERE id=@match" +
            (mode == null ? "" : " AND game_mode=@mode") + " FOR UPDATE" +
            (skipLocked ? " SKIP LOCKED" : ""), c, tx);
        cmd.Parameters.AddWithValue("match", matchId);
        if (mode != null) cmd.Parameters.AddWithValue("mode", mode);
        return cmd.ExecuteScalar() is int;
    }

    private NpgsqlCommand Exact(NpgsqlConnection c, NpgsqlTransaction tx, string sql)
    {
        var cmd = new NpgsqlCommand(sql, c, tx);
        cmd.Parameters.AddWithValue("match", matchId);
        cmd.Parameters.AddWithValue("worker", settings.WorkerId);
        cmd.Parameters.AddWithValue("epoch", _epoch);
        return cmd;
    }

    private void SetLocalWindow(long began)
    {
        _renewAfter = began + Stopwatch.Frequency * 15;
        Volatile.Write(ref _safeUntil, began + Stopwatch.Frequency * 45);
    }

    private bool Invalidate()
    {
        Volatile.Write(ref _safeUntil, 0);
        return false;
    }

    private GameRuleException Lost()
    {
        Invalidate();
        return new GameRuleException("Match actor lease is no longer active");
    }
}
