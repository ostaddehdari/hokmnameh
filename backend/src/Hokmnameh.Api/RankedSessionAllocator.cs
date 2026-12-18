using System.Security.Cryptography;
using System.Text;
using Hokmnameh.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Hokmnameh.Api;

// Internal MM-01 handoff only. A future trusted matchmaking service supplies the frozen
// candidate from authenticated Ready receipts; never bind these types to HTTP input.
internal sealed record RankedReadyMember(Guid AccountId, Guid QueueTicketId,
    Guid ReadyReceiptId, int Team, DateTimeOffset ReadyAt);
internal sealed record RankedReadyCandidate(Guid CandidateId, Guid ReservationId, Guid ServerId,
    DateTimeOffset ReadyOpenedAt, DateTimeOffset ReadyDeadline, bool MixedApproved,
    IReadOnlyList<RankedReadyMember> Members);
internal sealed record RankedAllocatedSeat(int Seat, Guid AccountId, Guid QueueTicketId,
    Guid ReadyReceiptId, DateTimeOffset ReadyAt);
internal sealed record RankedAllocation(Guid CandidateId, Guid ReservationId, Guid MatchId, Guid ServerId,
    string RulesetVersion, DateTimeOffset ReadyDeadline, string State, string? ReturnReason,
    IReadOnlyList<RankedAllocatedSeat> Seats)
{
    public string Mode => "ranked";
    public bool RequiresCut => true;
    public ulong FirstRoundNumber => 1;
}

internal enum RankedReturnReason { ServerUnavailable, WorkerRejected, ReservationExpired }

internal static class RankedSessionAllocatorRegistration
{
    public static IServiceCollection AddRankedSessionAllocator(this IServiceCollection services) =>
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var servers = config.GetSection("Hokm:Ranked:RegisteredServerIds").GetChildren()
                .Select(entry => Guid.TryParse(entry.Value, out var id) && id != Guid.Empty
                    ? id : throw new InvalidOperationException("Invalid ranked server registration"));
            return new RankedSessionAllocator(config.GetConnectionString("Postgres")
                ?? throw new InvalidOperationException("PostgreSQL required"), servers);
        });
}

// Durable prepared allocation, not a public room or a match-start event. The existing
// free/practice API cannot allocate a ranked room. Later worker activation must lock this
// row and persist the match and E-04 state atomically before publishing a session.
internal sealed class RankedSessionAllocator
{
    private readonly string _connectionString;
    private readonly HashSet<Guid> _registeredServers;
    private readonly TimeProvider _clock;

    public RankedSessionAllocator(string connectionString, IEnumerable<Guid> registeredServers,
        TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ArgumentException("PostgreSQL required");
        _connectionString = connectionString;
        _registeredServers = new HashSet<Guid>(registeredServers);
        _registeredServers.Remove(Guid.Empty);
        _clock = clock ?? TimeProvider.System;
    }

    internal static IReadOnlyList<RankedAllocatedSeat> ValidateRoster(RankedReadyCandidate candidate)
    {
        if (candidate.CandidateId == Guid.Empty || candidate.ReservationId == Guid.Empty ||
            candidate.ServerId == Guid.Empty || candidate.ReadyOpenedAt == default ||
            candidate.ReadyOpenedAt.Offset != TimeSpan.Zero || candidate.ReadyDeadline.Offset != TimeSpan.Zero ||
            candidate.ReadyDeadline <= candidate.ReadyOpenedAt || candidate.Members == null)
            throw new GameRuleException("Invalid ranked reservation");

        var members = candidate.Members.ToArray();
        if (members.Length != 4 || members.Any(m => m == null || m.AccountId == Guid.Empty ||
            m.QueueTicketId == Guid.Empty || m.ReadyReceiptId == Guid.Empty || m.Team is < 0 or > 1 ||
            m.ReadyAt.Offset != TimeSpan.Zero || m.ReadyAt < candidate.ReadyOpenedAt || m.ReadyAt >= candidate.ReadyDeadline) ||
            members.Select(m => m.AccountId).Distinct().Count() != 4 ||
            members.Select(m => m.ReadyReceiptId).Distinct().Count() != 4 ||
            members.Count(m => m.Team == 0) != 2 || members.Count(m => m.Team == 1) != 2)
            throw new GameRuleException("Four distinct Ready humans with two fixed teams required");

        var tickets = members.GroupBy(m => m.QueueTicketId).ToArray();
        if (tickets.Any(t => t.Count() is < 1 or > 2 || t.Select(m => m.Team).Distinct().Count() != 1))
            throw new GameRuleException("Party cannot be split or contain more than two players");
        if (tickets.Length == 3 && !candidate.MixedApproved)
            throw new GameRuleException("Mixed candidate requires prior matchmaking policy approval");

        var seats = new RankedAllocatedSeat[4];
        for (var team = 0; team < 2; team++)
        {
            var teamMembers = members.Where(m => m.Team == team).OrderBy(m => m.AccountId).ToArray();
            for (var i = 0; i < 2; i++)
            {
                var member = teamMembers[i];
                var seat = team + 2 * i;
                seats[seat] = new RankedAllocatedSeat(seat, member.AccountId, member.QueueTicketId,
                    member.ReadyReceiptId, member.ReadyAt);
            }
        }
        return Array.AsReadOnly(seats);
    }

    // Only a replay-validated Ready check may cross the allocator boundary.
    // The future queue adapter must restore this value from one committed
    // reservation/journal snapshot and fence that revision before calling us.
    // A caller cannot turn a count of four or arbitrary receipt IDs into a
    // session by constructing a RankedReadyCandidate directly.
    public RankedAllocation Allocate(RankedReadyCheck committedReady, Guid reservationId,
        long fence, int expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(committedReady);
        var candidate = committedReady.ToAllocatorReplayCandidate(reservationId, fence,
            expectedRevision, _clock.GetUtcNow());
        if (candidate == null)
            throw new GameRuleException("Four committed Ready answers are required before allocation");
        return AllocateCandidate(candidate, fence, expectedRevision);
    }

    private RankedAllocation AllocateCandidate(RankedReadyCandidate candidate,long fence,int expectedRevision)
    {
        var seats = ValidateRoster(candidate);
        var fingerprint = Fingerprint(candidate, seats);
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        using var tx = connection.BeginTransaction();
        LockCandidate(connection, tx, candidate.CandidateId);
        var existing = Read(connection, tx, candidate.CandidateId);
        // Replay of an already accepted immutable reservation works after the deadline;
        // it returns its current status and original MatchId, it never creates another.
        if (existing != null)
        {
            if (!CryptographicOperations.FixedTimeEquals(existing.Fingerprint, fingerprint))
                throw new GameRuleException("Ranked candidate changed after allocation");
            tx.Commit();
            return existing.Allocation;
        }

        var now = _clock.GetUtcNow();
        if (!_registeredServers.Contains(candidate.ServerId) || now >= candidate.ReadyDeadline ||
            now < candidate.ReadyOpenedAt || seats.Any(s => s.ReadyAt > now))
            throw new GameRuleException("Ranked reservation expired, not Ready, or server unavailable");

        // Serialize with Ready expiry/return and re-read the authoritative
        // persisted journal inside the allocation transaction. A caller's
        // stale all-ready object cannot create a match after its tickets return.
        var persisted=PostgresRankedReadyStore.ReadForAllocationAsync(connection,tx,candidate.ReservationId)
            .GetAwaiter().GetResult();
        RankedReadyCandidate? durableCandidate;
        try { durableCandidate=persisted?.ToAllocatorCandidate(candidate.ReservationId,fence,expectedRevision,now); }
        catch(InvalidOperationException){throw new GameRuleException("Stale committed Ready journal");}
        if(durableCandidate==null||!CryptographicOperations.FixedTimeEquals(fingerprint,
            Fingerprint(durableCandidate,ValidateRoster(durableCandidate))))
            throw new GameRuleException("Missing or changed committed Ready journal");

        // Active human account check is local. Session/party/eligibility/network policy
        // are validated by the trusted matchmaking dependency before supplying this record.
        using (var accounts = new NpgsqlCommand("""
            SELECT id FROM accounts WHERE id=ANY(@accounts) AND status='active' ORDER BY id FOR UPDATE
            """, connection, tx))
        {
            accounts.Parameters.AddWithValue("accounts", seats.Select(s => s.AccountId).ToArray());
            using var reader = accounts.ExecuteReader();
            var count = 0;
            while (reader.Read()) count++;
            if (count != 4) throw new GameRuleException("Ranked allocation requires four active accounts");
        }
        if(RankedRecoveryGate.IsRestrictedAsync(connection,tx,seats.Select(s=>s.AccountId).ToArray(),now).GetAwaiter().GetResult())
            throw new GameRuleException("Ranked recovery requirement is active");

        try
        {
            using (var create = new NpgsqlCommand("""
                INSERT INTO ranked_session_allocations_v1(candidate_id,reservation_id,match_id,server_id,
                    ruleset_version,candidate_fingerprint,ready_deadline)
                VALUES (@candidate,@reservation,@match,@server,@ruleset,@hash,@deadline)
                """, connection, tx))
            {
                create.Parameters.AddWithValue("candidate", candidate.CandidateId);
                create.Parameters.AddWithValue("reservation", candidate.ReservationId);
                create.Parameters.AddWithValue("match", Guid.NewGuid());
                create.Parameters.AddWithValue("server", candidate.ServerId);
                create.Parameters.AddWithValue("ruleset", ClassicRules.ImmutableId);
                create.Parameters.AddWithValue("hash", fingerprint);
                create.Parameters.AddWithValue("deadline", candidate.ReadyDeadline);
                create.ExecuteNonQuery();
            }
            // Stable lock/insert order for intersecting groups. DB PKs enforce exclusivity
            // even when requests arrive concurrently in different API processes.
            foreach (var seat in seats.OrderBy(s => s.AccountId))
            {
                using var insert = new NpgsqlCommand("""
                    INSERT INTO ranked_session_allocation_seats_v1(candidate_id,seat,account_id,
                        queue_ticket_id,ready_receipt_id,ready_at)
                    VALUES (@candidate,@seat,@account,@ticket,@receipt,@ready);
                    INSERT INTO ranked_active_allocation_claims_v1(account_id,candidate_id)
                    VALUES (@account,@candidate);
                    """, connection, tx);
                insert.Parameters.AddWithValue("candidate", candidate.CandidateId);
                insert.Parameters.AddWithValue("seat", (short)seat.Seat);
                insert.Parameters.AddWithValue("account", seat.AccountId);
                insert.Parameters.AddWithValue("ticket", seat.QueueTicketId);
                insert.Parameters.AddWithValue("receipt", seat.ReadyReceiptId);
                insert.Parameters.AddWithValue("ready", seat.ReadyAt);
                insert.ExecuteNonQuery();
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        { throw new GameRuleException("Ranked reservation, Ready receipt, or player already allocated"); }

        var created = Read(connection, tx, candidate.CandidateId)
            ?? throw new InvalidOperationException("Ranked allocation is missing");
        tx.Commit();
        return created.Allocation;
    }

    // Called only on definitive pre-start failure, never on ambiguous connectivity loss.
    // Queue adapter uses ReservationId as its durable deduplication key and keeps each
    // ticket intact, including the two members of a Duo. Claims remain until its ack.
    public RankedAllocation RequestQueueReturn(Guid candidateId, Guid matchId, RankedReturnReason reason)
    {
        var reasonCode = reason switch
        {
            RankedReturnReason.ServerUnavailable => "server_unavailable",
            RankedReturnReason.WorkerRejected => "worker_rejected",
            RankedReturnReason.ReservationExpired => "reservation_expired",
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        using var tx = connection.BeginTransaction();
        LockCandidate(connection, tx, candidateId);
        var stored = RequireAllocation(connection, tx, candidateId, matchId);
        if (stored.Allocation.State is "return_pending" or "returned")
        { tx.Commit(); return stored.Allocation; }
        if (stored.Allocation.State != "prepared" || MatchExists(connection, tx, matchId))
            throw new GameRuleException("Cannot return a started or possibly started ranked allocation");

        using (var update = new NpgsqlCommand("""
            UPDATE ranked_session_allocations_v1 SET state='return_pending',return_reason=@reason,
                return_requested_at=now() WHERE candidate_id=@candidate AND state='prepared'
            """, connection, tx))
        {
            update.Parameters.AddWithValue("candidate", candidateId);
            update.Parameters.AddWithValue("reason", reasonCode);
            if (update.ExecuteNonQuery() != 1) throw new GameRuleException("Ranked allocation changed");
        }
        var pending = RequireAllocation(connection, tx, candidateId, matchId).Allocation;
        tx.Commit();
        return pending;
    }

    // A trusted queue adapter acknowledges only after atomically restoring the original
    // tickets/wait history. Repeat acknowledgement must carry the same durable receipt.
    public RankedAllocation ConfirmQueueReturn(Guid candidateId, Guid matchId, Guid queueReceiptId)
    {
        if (queueReceiptId == Guid.Empty) throw new GameRuleException("Queue receipt is required");
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        using var tx = connection.BeginTransaction();
        LockCandidate(connection, tx, candidateId);
        var stored = RequireAllocation(connection, tx, candidateId, matchId);
        if (stored.Allocation.State == "returned")
        {
            if (stored.QueueReceiptId != queueReceiptId) throw new GameRuleException("Queue receipt changed");
            tx.Commit(); return stored.Allocation;
        }
        if (stored.Allocation.State != "return_pending" || MatchExists(connection, tx, matchId))
            throw new GameRuleException("Ranked queue return is not pending or match exists");

        // An internal receipt alone is insufficient. The fenced Ready journal
        // must have committed its expiry and returned the exact intact tickets.
        var returnedReady=PostgresRankedReadyStore.ReadForAllocationAsync(connection,tx,stored.Allocation.ReservationId)
            .GetAwaiter().GetResult();
        var ticketIds=stored.Allocation.Seats.Select(s=>s.QueueTicketId).Distinct().Order().ToArray();
        if(returnedReady is not {Status:RankedReadyStatus.Expired} ||
            !returnedReady.ReadyTicketsToReturn().Select(x=>x.TicketId).Order().SequenceEqual(ticketIds))
            throw new GameRuleException("Durable queue return not yet committed");
        using(var tickets=new NpgsqlCommand("""
            SELECT count(*) FROM ranked_queue_tickets_v1
            WHERE ticket_id=ANY(@ids) AND reservation_id IS NULL AND state IN ('queued','cancelled')
            """,connection,tx))
        {
            tickets.Parameters.AddWithValue("ids",ticketIds);
            if(tickets.ExecuteScalar() is not long count||count!=ticketIds.Length)
                throw new GameRuleException("Returned queue ticket state is inconsistent");
        }
        using (var update = new NpgsqlCommand("""
            UPDATE ranked_session_allocations_v1 SET state='returned',queue_receipt_id=@receipt,
                returned_at=now() WHERE candidate_id=@candidate AND state='return_pending'
            """, connection, tx))
        {
            update.Parameters.AddWithValue("candidate", candidateId);
            update.Parameters.AddWithValue("receipt", queueReceiptId);
            if (update.ExecuteNonQuery() != 1) throw new GameRuleException("Ranked allocation changed");
        }
        using (var release = new NpgsqlCommand("""
            DELETE FROM ranked_active_allocation_claims_v1 WHERE candidate_id=@candidate
            """, connection, tx))
        {
            release.Parameters.AddWithValue("candidate", candidateId);
            if (release.ExecuteNonQuery() != 4) throw new GameRuleException("Ranked allocation claims are incomplete");
        }
        var returned = RequireAllocation(connection, tx, candidateId, matchId).Allocation;
        tx.Commit();
        return returned;
    }

    // Restart-safe discovery for the future queue adapter. Acknowledgement is always
    // separate and idempotent; reading this list does not consume an event.
    // Select unlocked rows oldest-first and keep that order. Skipped rows stay
    // pending for the next scan; these read locks are not a delivery lease.
    public IReadOnlyList<RankedAllocation> PendingQueueReturns(int limit = 64)
    {
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        using var tx = connection.BeginTransaction();
        var candidateIds = new List<Guid>();
        using (var pending = new NpgsqlCommand("""
            SELECT candidate_id FROM ranked_session_allocations_v1
            WHERE state='return_pending' ORDER BY return_requested_at,candidate_id LIMIT @limit
            FOR UPDATE SKIP LOCKED
            """, connection, tx))
        {
            pending.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 256));
            using var rows = pending.ExecuteReader();
            while (rows.Read()) candidateIds.Add(rows.GetGuid(0));
        }
        var result = new List<RankedAllocation>(candidateIds.Count);
        foreach (var candidateId in candidateIds)
        {
            var allocation = Read(connection, tx, candidateId)?.Allocation;
            if (allocation?.State == "return_pending") result.Add(allocation);
        }
        tx.Commit();
        return result.AsReadOnly();
    }

    private static byte[] Fingerprint(RankedReadyCandidate candidate, IReadOnlyList<RankedAllocatedSeat> seats)
    {
        var canonical = new StringBuilder(FormattableString.Invariant(
            $"ranked-allocation-v1|{candidate.CandidateId:N}|{candidate.ReservationId:N}|{candidate.ServerId:N}|{candidate.ReadyOpenedAt.UtcTicks}|{candidate.ReadyDeadline.UtcTicks}|{(candidate.MixedApproved ? 1 : 0)}"));
        foreach (var seat in seats)
            canonical.Append(FormattableString.Invariant(
                $"|{seat.Seat}:{seat.AccountId:N}:{seat.QueueTicketId:N}:{seat.ReadyReceiptId:N}:{seat.ReadyAt.UtcTicks}"));
        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
    }

    internal static void LockCandidate(NpgsqlConnection connection, NpgsqlTransaction tx, Guid candidateId)
    {
        if (candidateId == Guid.Empty) throw new GameRuleException("Candidate ID is required");
        using var cmd = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(hashtextextended(CAST(@candidate AS text),76104))
            """, connection, tx);
        cmd.Parameters.AddWithValue("candidate", candidateId);
        cmd.ExecuteNonQuery();
    }

    private static bool MatchExists(NpgsqlConnection connection, NpgsqlTransaction tx, Guid matchId)
    {
        using var cmd = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM recorded_matches WHERE id=@match)", connection, tx);
        cmd.Parameters.AddWithValue("match", matchId);
        return (bool)(cmd.ExecuteScalar() ?? true);
    }

    private static StoredAllocation RequireAllocation(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid candidateId, Guid matchId)
    {
        var stored = Read(connection, tx, candidateId);
        if (stored == null || stored.Allocation.MatchId != matchId)
            throw new GameRuleException("Ranked allocation not found");
        return stored;
    }

    internal sealed record StoredAllocation(RankedAllocation Allocation, byte[] Fingerprint, Guid? QueueReceiptId);

    // Existing allocations are always read from persistent rows, never regenerated.
    // The row lock also fences the future worker-start transaction.
    internal static StoredAllocation? Read(NpgsqlConnection connection, NpgsqlTransaction tx, Guid candidateId)
    {
        Guid reservationId, matchId, serverId;
        string ruleset, state;
        string? returnReason;
        byte[] fingerprint;
        Guid? queueReceipt;
        DateTimeOffset deadline;
        using (var cmd = new NpgsqlCommand("""
            SELECT reservation_id,match_id,server_id,ruleset_version,ready_deadline,state,
                   return_reason,candidate_fingerprint,queue_receipt_id
            FROM ranked_session_allocations_v1 WHERE candidate_id=@candidate FOR UPDATE
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue("candidate", candidateId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            reservationId = reader.GetGuid(0); matchId = reader.GetGuid(1); serverId = reader.GetGuid(2);
            ruleset = reader.GetString(3); deadline = reader.GetFieldValue<DateTimeOffset>(4); state = reader.GetString(5);
            returnReason = reader.IsDBNull(6) ? null : reader.GetString(6);
            fingerprint = reader.GetFieldValue<byte[]>(7);
            queueReceipt = reader.IsDBNull(8) ? null : reader.GetGuid(8);
        }

        using var roster = new NpgsqlCommand("""
            SELECT seat,account_id,queue_ticket_id,ready_receipt_id,ready_at
            FROM ranked_session_allocation_seats_v1 WHERE candidate_id=@candidate ORDER BY seat
            """, connection, tx);
        roster.Parameters.AddWithValue("candidate", candidateId);
        using var rows = roster.ExecuteReader();
        var seats = new List<RankedAllocatedSeat>(4);
        while (rows.Read()) seats.Add(new RankedAllocatedSeat(rows.GetInt16(0), rows.GetGuid(1),
            rows.GetGuid(2), rows.GetGuid(3), rows.GetFieldValue<DateTimeOffset>(4)));
        var rosterAccounts = new HashSet<Guid>();
        var rosterReceipts = new HashSet<Guid>();
        if (deadline == default || deadline.Offset != TimeSpan.Zero || seats.Count != 4 ||
            seats.Where((s, i) => s.Seat != i).Any() ||
            seats.Any(s => s.AccountId == Guid.Empty || s.QueueTicketId == Guid.Empty ||
                s.ReadyReceiptId == Guid.Empty || s.ReadyAt == default ||
                s.ReadyAt.Offset != TimeSpan.Zero || s.ReadyAt >= deadline ||
                !rosterAccounts.Add(s.AccountId) || !rosterReceipts.Add(s.ReadyReceiptId)) ||
            seats.GroupBy(s => s.QueueTicketId).Any(g => g.Count() > 2 ||
                g.Select(s => s.Seat % 2).Distinct().Count() != 1))
            throw new GameRuleException("Stored ranked allocation roster is invalid");
        return new StoredAllocation(new RankedAllocation(candidateId, reservationId, matchId, serverId,
            ruleset, deadline, state, returnReason, seats.AsReadOnly()), fingerprint, queueReceipt);
    }
}

// Bounded restart-safe reconciliation of definitive PRE-START returns only.
// This worker is intentionally not auto-started or registered in Production.
// It consumes durable pending rows, never fabricates a failed worker verdict.
// Stable receipts allow concurrent workers and lost acknowledgements to replay
// the exact same return without releasing claims before ticket restoration.
internal sealed class RankedQueueReturnReconciler(RankedSessionAllocator allocator,
    PostgresRankedReadyStore ready,TimeProvider clock)
{
    internal static Guid Receipt(RankedAllocation allocation)
    {
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"ranked-return-v1|{allocation.CandidateId:N}|{allocation.ReservationId:N}|{allocation.MatchId:N}")));
        return new Guid(hash.AsSpan(0,16));
    }

    internal async Task<RankedAllocation?> ReconcileAsync(RankedAllocation pending,CancellationToken ct=default)
    {
        if(pending.State!="return_pending"||pending.CandidateId==Guid.Empty||
            pending.ReservationId==Guid.Empty||pending.MatchId==Guid.Empty)return null;
        ct.ThrowIfCancellationRequested();
        var utc=clock.GetUtcNow().ToUniversalTime();
        var now=new DateTimeOffset(utc.Ticks-utc.Ticks%10,TimeSpan.Zero);
        var journal=await ready.ReadInternalAsync(pending.ReservationId,ct);
        if(journal is null)return null;
        // A failed pre-start request can be early, but the committed Ready
        // deadline is not bypassed. Pending rows remain discoverable on restart.
        if(journal.Status!=RankedReadyStatus.Expired)
        {
            if(journal.Status!=RankedReadyStatus.AllReady||now<journal.Deadline)return null;
            journal=await ready.ExpireAsync(journal.ReservationId,journal.Fence,journal.Revision,now,ct)
                ??await ready.ReadInternalAsync(pending.ReservationId,ct);
        }
        if(journal?.Status!=RankedReadyStatus.Expired)return null;
        ct.ThrowIfCancellationRequested();
        // ConfirmQueueReturn rechecks original tickets/current allocation under lock.
        return allocator.ConfirmQueueReturn(pending.CandidateId,pending.MatchId,Receipt(pending));
    }

    internal async Task<int> RunBatchAsync(int limit=64,CancellationToken ct=default)
    {
        var pending=allocator.PendingQueueReturns(Math.Clamp(limit,1,256));
        int completed=0;
        foreach(var row in pending)
        {
            ct.ThrowIfCancellationRequested();
            if(await ReconcileAsync(row,ct) is {State:"returned"})completed++;
        }
        return completed;
    }
}
