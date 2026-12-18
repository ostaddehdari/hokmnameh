using Npgsql;
using NpgsqlTypes;
using System.Security.Cryptography;
using System.Text.Json;

namespace Hokmnameh.Api;

// Durable pre-allocator Ready journal. Authenticated service supplies the selected
// policy candidate, server, caller and clock. There is no live match start here.
// A prepared allocation revalidates this journal inside its own transaction; no live match-start is exposed.
internal sealed class PostgresRankedReadyStore(string connectionString)
{
    private sealed record Locked(RankedReadyCheck Check,byte[] Fingerprint,Guid[] TicketIds);

    public async Task<RankedReadyCheck?> ReserveAsync(RankedCandidateProposal proposal,Guid candidateId,Guid reservationId,
        Guid serverId,string policyVersion,DateTimeOffset now,TimeSpan readyWindow,CancellationToken ct=default,RankedRehearsalBinding? rehearsal=null)
    {
        if(candidateId==Guid.Empty||reservationId==Guid.Empty||serverId==Guid.Empty||
            string.IsNullOrWhiteSpace(policyVersion)||policyVersion.Length>64||now.Offset!=TimeSpan.Zero||
            now.Ticks%10!=0||readyWindow<=TimeSpan.Zero||readyWindow>TimeSpan.FromMinutes(10)||
            readyWindow.Ticks%10!=0||readyWindow>DateTimeOffset.MaxValue-now) return null;
        if(rehearsal is { } bound&&(bound.PointerRevision<=0||bound.PolicyVersion!=policyVersion||bound.OperatorId==Guid.Empty||
            bound.CandidateId!=candidateId||!RankedNetworkPolicy.ValidRegion(bound.Region)||
            bound.After is { } cursor&&(cursor.Age.Offset!=TimeSpan.Zero||cursor.Ticket==Guid.Empty)))return null;
        var ticketIds=proposal.Tickets.Select(t=>t.TicketId).Order().ToArray();
        var fingerprint=rehearsal==null?
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {candidateId,reservationId,serverId,policyVersion,readyWindow,proposal.Lineup,proposal.Tickets})):
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {candidateId,reservationId,serverId,policyVersion,readyWindow,proposal.Lineup,proposal.Tickets,rehearsal}));
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var advisory=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))",c,tx))
        {
            advisory.Parameters.AddWithValue("key",$"ranked-ready-v1:{reservationId:N}");
            await advisory.ExecuteNonQueryAsync(ct);
        }
        var existing=await ReadLocked(c,tx,reservationId,ct);
        if(existing is not null)
            return CryptographicOperations.FixedTimeEquals(existing.Fingerprint,fingerprint)?existing.Check:null;

        // Stable ticket locking prevents intersecting proposals from claiming the same
        // humans. Queue claims survive throughout Ready; no release gap exists.
        await using(var ticketLock=new NpgsqlCommand("""
            SELECT state FROM ranked_queue_tickets_v1 WHERE ticket_id=ANY(@ids) ORDER BY ticket_id FOR UPDATE
            """,c,tx))
        {
            ticketLock.Parameters.AddWithValue("ids",ticketIds);
            await using var r=await ticketLock.ExecuteReaderAsync(ct);int n=0;
            while(await r.ReadAsync(ct)){if(r.GetString(0)!="queued") return null;n++;}
            if(n!=ticketIds.Length) return null;
        }
        var rows=new List<(Guid Ticket,Guid Account,short Index,DateTimeOffset Age,bool Mix)>();
        await using(var cmd=new NpgsqlCommand("""
            SELECT t.ticket_id,m.account_id,m.member_index,t.enqueued_at,t.may_mix
            FROM ranked_queue_tickets_v1 t JOIN ranked_queue_members_v1 m USING(ticket_id)
            JOIN ranked_queue_claims_v1 q ON q.account_id=m.account_id AND q.ticket_id=t.ticket_id
            JOIN accounts a ON a.id=m.account_id AND a.status='active'
            WHERE t.ticket_id=ANY(@ids)
              AND NOT EXISTS(SELECT 1 FROM ranked_active_allocation_claims_v1 a WHERE a.account_id=m.account_id)
            ORDER BY t.ticket_id,m.member_index
            """,c,tx))
        {
            cmd.Parameters.AddWithValue("ids",ticketIds);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct)) rows.Add((r.GetGuid(0),r.GetGuid(1),r.GetInt16(2),r.GetFieldValue<DateTimeOffset>(3),r.GetBoolean(4)));
        }
        if(rows.Count!=4||rows.Select(x=>x.Account).Distinct().Count()!=4) return null;
        if(await RankedRecoveryGate.IsRestrictedAsync(c,tx,rows.Select(x=>x.Account).ToArray(),now,ct))return null;
        var tickets=ToTickets(rows);
        long fence;
        await using(var add=new NpgsqlCommand("""
            INSERT INTO ranked_ready_reservations_v1(reservation_id,candidate_id,server_id,lineup_kind,policy_version,opened_at,deadline,fingerprint)
            VALUES(@reservation,@candidate,@server,@kind,@policy,@now,@deadline,@hash)
            ON CONFLICT DO NOTHING RETURNING fence
            """,c,tx))
        {
            add.Parameters.AddWithValue("reservation",reservationId);add.Parameters.AddWithValue("candidate",candidateId);
            add.Parameters.AddWithValue("server",serverId);add.Parameters.AddWithValue("kind",(short)proposal.Lineup.Kind);
            add.Parameters.AddWithValue("policy",policyVersion);add.Parameters.AddWithValue("now",now);
            add.Parameters.AddWithValue("deadline",now+readyWindow);add.Parameters.AddWithValue("hash",fingerprint);
            if(await add.ExecuteScalarAsync(ct) is not long value) return null;fence=value;
        }
        if(rehearsal is { } binding)
        {
            await using var bind=new NpgsqlCommand("""
                INSERT INTO ranked_policy_rehearsal_reservations_v1(reservation_id,pointer_revision,policy_version,operator_id,region,candidate_id,cursor_age,cursor_ticket)
                SELECT @reservation,@revision,@policy,@actor,@region,@candidate,@age,@ticket
                FROM ranked_policy_rehearsal_transitions_v1 WHERE revision=@revision AND to_version=@policy
                ON CONFLICT DO NOTHING
                """,c,tx);
            bind.Parameters.AddWithValue("reservation",reservationId);bind.Parameters.AddWithValue("revision",binding.PointerRevision);
            bind.Parameters.AddWithValue("policy",binding.PolicyVersion);bind.Parameters.AddWithValue("actor",binding.OperatorId);
            bind.Parameters.AddWithValue("region",binding.Region);bind.Parameters.AddWithValue("candidate",candidateId);
            bind.Parameters.Add("age",NpgsqlDbType.TimestampTz).Value=(object?)binding.After?.Age??DBNull.Value;
            bind.Parameters.Add("ticket",NpgsqlDbType.Uuid).Value=(object?)binding.After?.Ticket??DBNull.Value;
            if(await bind.ExecuteNonQueryAsync(ct)!=1)return null;
        }
        RankedReadyCheck check;
        try{check=proposal.OpenFromCommittedReservation(candidateId,reservationId,serverId,fence,tickets,now,readyWindow);}
        catch(InvalidOperationException){return null;}
        catch(ArgumentException){return null;}
        RankedQueueSeat[] seats=[proposal.Lineup.Team0First,proposal.Lineup.Team0Second,proposal.Lineup.Team1First,proposal.Lineup.Team1Second];
        for(short i=0;i<4;i++)
        {
            await using var add=new NpgsqlCommand("""
                INSERT INTO ranked_ready_members_v1(reservation_id,slot,account_id,ticket_id)
                VALUES(@reservation,@slot,@account,@ticket)
                """,c,tx);
            add.Parameters.AddWithValue("reservation",reservationId);add.Parameters.AddWithValue("slot",i);
            add.Parameters.AddWithValue("account",seats[i].AccountId);add.Parameters.AddWithValue("ticket",seats[i].TicketId);
            if(await add.ExecuteNonQueryAsync(ct)!=1) return null;
        }
        await using(var update=new NpgsqlCommand("""
            UPDATE ranked_queue_tickets_v1 SET state='reserved',reservation_id=@reservation
            WHERE ticket_id=ANY(@ids) AND state='queued'
            """,c,tx))
        {
            update.Parameters.AddWithValue("reservation",reservationId);update.Parameters.AddWithValue("ids",ticketIds);
            if(await update.ExecuteNonQueryAsync(ct)!=ticketIds.Length) return null;
        }
        await tx.CommitAsync(ct);return check;
    }

    public async Task<RankedReadyCheck?> ReadInternalAsync(Guid reservationId,CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var result=await ReadLocked(c,tx,reservationId,ct);
        await tx.CommitAsync(ct);return result?.Check;
    }

    // Allocator must call this inside its own transaction: ReadLocked takes
    // the reservation row lock and validates the complete persisted journal.
    internal static async Task<RankedReadyCheck?> ReadForAllocationAsync(NpgsqlConnection c,
        NpgsqlTransaction tx,Guid reservation,CancellationToken ct=default)
        => (await ReadLocked(c,tx,reservation,ct))?.Check;

    public async Task<RankedReadyCheck?> RespondAsync(Guid reservationId,long fence,int expectedRevision,Guid account,
        Guid ticketId,Guid receipt,RankedReadyDecision decision,DateTimeOffset now,CancellationToken ct=default)
    {
        if(now.Ticks%10!=0) return null;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var locked=await ReadLocked(c,tx,reservationId,ct);if(locked is null) return null;
        RankedReadyCheck next;
        try{next=locked.Check.Respond(reservationId,fence,expectedRevision,account,ticketId,receipt,decision,now);}
        catch(InvalidOperationException){return null;}
        catch(ArgumentException){return null;}
        if(ReferenceEquals(next,locked.Check)) return next;
        await using(var add=new NpgsqlCommand("""
            INSERT INTO ranked_ready_answers_v1(reservation_id,revision,account_id,ticket_id,receipt_id,decision,answered_at)
            VALUES(@reservation,@revision,@account,@ticket,@receipt,@decision,@now) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            add.Parameters.AddWithValue("reservation",reservationId);add.Parameters.AddWithValue("revision",next.Revision);
            add.Parameters.AddWithValue("account",account);add.Parameters.AddWithValue("ticket",ticketId);
            add.Parameters.AddWithValue("receipt",receipt);add.Parameters.AddWithValue("decision",(short)decision);
            add.Parameters.AddWithValue("now",now);
            if(await add.ExecuteNonQueryAsync(ct)!=1) return null;
        }
        if(!await SaveStatus(c,tx,next,locked.Check.Revision,null,ct)) return null;
        if(next.Status==RankedReadyStatus.Declined&&!await ReturnOrCancel(c,tx,locked.TicketIds,next,ct)) return null;
        await tx.CommitAsync(ct);return next;
    }

    // Safe worker restart: replay
    // exact journal and persist expiry under the same fence; ready intact tickets
    // return retaining enqueued_at, unready tickets release all claims.
    public async Task<RankedReadyCheck?> ExpireAsync(Guid reservationId,long fence,int expectedRevision,DateTimeOffset now,CancellationToken ct=default)
    {
        if(now.Ticks%10!=0) return null;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var locked=await ReadLocked(c,tx,reservationId,ct);if(locked is null) return null;
        RankedReadyCheck next;
        try{next=locked.Check.ExpireBeforeAllocation(reservationId,fence,expectedRevision,now);}
        catch(InvalidOperationException){return null;}
        if(ReferenceEquals(next,locked.Check)) return next;
        // Allocate holds this reservation lock while creating the durable
        // prepared row. Expiry may return its tickets only after a definitive
        // pre-start failure is marked return_pending; started/ambiguous stays fenced.
        await using(var allocation=new NpgsqlCommand("""
            SELECT state FROM ranked_session_allocations_v1 WHERE reservation_id=@reservation
            """,c,tx))
        {
            allocation.Parameters.AddWithValue("reservation",reservationId);
            var state=await allocation.ExecuteScalarAsync(ct) as string;
            if(state is not null&&state!="return_pending")return null;
        }
        if(!await SaveStatus(c,tx,next,locked.Check.Revision,now,ct)||
            !await ReturnOrCancel(c,tx,locked.TicketIds,next,ct)) return null;
        await tx.CommitAsync(ct);return next;
    }

    private static async Task<bool> SaveStatus(NpgsqlConnection c,NpgsqlTransaction tx,RankedReadyCheck next,
        int prior,DateTimeOffset? expiry,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("""
            UPDATE ranked_ready_reservations_v1 SET revision=@revision,status=@status,expired_at=@expiry
            WHERE reservation_id=@reservation AND fence=@fence AND revision=@prior
            """,c,tx);
        cmd.Parameters.AddWithValue("revision",next.Revision);cmd.Parameters.AddWithValue("status",(short)next.Status);
        cmd.Parameters.Add("expiry",NpgsqlDbType.TimestampTz).Value=(object?)expiry??DBNull.Value;
        cmd.Parameters.AddWithValue("reservation",next.ReservationId);cmd.Parameters.AddWithValue("fence",next.Fence);
        cmd.Parameters.AddWithValue("prior",prior);return await cmd.ExecuteNonQueryAsync(ct)==1;
    }

    private static async Task<bool> ReturnOrCancel(NpgsqlConnection c,NpgsqlTransaction tx,Guid[] ticketIds,RankedReadyCheck check,CancellationToken ct)
    {
        var ready=check.ReadyTicketsToReturn().Select(t=>t.TicketId).ToHashSet();
        foreach(var ticket in ticketIds.Order())
        {
            var retained=ready.Contains(ticket);
            await using(var guard=new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM ranked_queue_claims_v1 WHERE ticket_id=@ticket)=
                       (SELECT count(*) FROM ranked_queue_members_v1 WHERE ticket_id=@ticket)
                """,c,tx))
            {
                guard.Parameters.AddWithValue("ticket",ticket);
                if(await guard.ExecuteScalarAsync(ct) is not true) return false;
            }
            await using(var update=new NpgsqlCommand("""
                UPDATE ranked_queue_tickets_v1 SET state=@state,reservation_id=NULL
                WHERE ticket_id=@ticket AND reservation_id=@reservation AND state='reserved'
                """,c,tx))
            {
                update.Parameters.AddWithValue("state",retained?"queued":"cancelled");update.Parameters.AddWithValue("ticket",ticket);
                update.Parameters.AddWithValue("reservation",check.ReservationId);
                if(await update.ExecuteNonQueryAsync(ct)!=1) return false;
            }
            if(!retained)
            {
                await using var release=new NpgsqlCommand("DELETE FROM ranked_queue_claims_v1 WHERE ticket_id=@ticket",c,tx);
                release.Parameters.AddWithValue("ticket",ticket);
                if(await release.ExecuteNonQueryAsync(ct) is not(1 or 2)) return false;
            }
        }
        return true;
    }

    private static RankedQueueTicket[] ToTickets(List<(Guid Ticket,Guid Account,short Index,DateTimeOffset Age,bool Mix)> rows)=>
        rows.GroupBy(r=>r.Ticket).Select(g=>
        {
            var members=g.OrderBy(r=>r.Index).ToArray();
            if(members.Length is <1 or >2||members[0].Index!=0||(members.Length==2&&members[1].Index!=1))
                throw new InvalidOperationException("Corrupt persisted ticket roster.");
            return new RankedQueueTicket(g.Key,members[0].Account,members.Length==2?members[1].Account:null,members[0].Age,members[0].Mix);
        }).ToArray();

    private static async Task<Locked?> ReadLocked(NpgsqlConnection c,NpgsqlTransaction tx,Guid reservation,CancellationToken ct)
    {
        Guid candidate,server;long fence;RankedLineupKind kind;DateTimeOffset opened,deadline;int revision;RankedReadyStatus status;
        DateTimeOffset? expired;byte[] hash;
        await using(var cmd=new NpgsqlCommand("""
            SELECT candidate_id,server_id,fence,lineup_kind,opened_at,deadline,revision,status,expired_at,fingerprint
            FROM ranked_ready_reservations_v1 WHERE reservation_id=@reservation FOR UPDATE
            """,c,tx))
        {
            cmd.Parameters.AddWithValue("reservation",reservation);await using var r=await cmd.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)) return null;
            candidate=r.GetGuid(0);server=r.GetGuid(1);fence=r.GetInt64(2);kind=(RankedLineupKind)r.GetInt16(3);
            opened=r.GetFieldValue<DateTimeOffset>(4);deadline=r.GetFieldValue<DateTimeOffset>(5);revision=r.GetInt32(6);
            status=(RankedReadyStatus)r.GetInt16(7);expired=r.IsDBNull(8)?null:r.GetFieldValue<DateTimeOffset>(8);hash=(byte[])r.GetValue(9);
        }
        var rows=new List<(Guid Ticket,Guid Account,short Index,DateTimeOffset Age,bool Mix)>();
        var seats=new List<RankedQueueSeat>();
        await using(var cmd=new NpgsqlCommand("""
            SELECT s.slot,s.ticket_id,s.account_id,m.member_index,t.enqueued_at,t.may_mix
            FROM ranked_ready_members_v1 s JOIN ranked_queue_members_v1 m ON m.ticket_id=s.ticket_id AND m.account_id=s.account_id
            JOIN ranked_queue_tickets_v1 t ON t.ticket_id=s.ticket_id
            WHERE s.reservation_id=@reservation ORDER BY s.slot
            """,c,tx))
        {
            cmd.Parameters.AddWithValue("reservation",reservation);await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))
            {
                int slot=r.GetInt16(0);if(slot!=seats.Count) throw new InvalidOperationException("Corrupt Ready slots.");
                seats.Add(new(r.GetGuid(1),r.GetGuid(2),slot/2));
                rows.Add((r.GetGuid(1),r.GetGuid(2),r.GetInt16(3),r.GetFieldValue<DateTimeOffset>(4),r.GetBoolean(5)));
            }
        }
        if(seats.Count!=4) throw new InvalidOperationException("Incomplete persisted Ready roster.");
        var lineup=new RankedLineup(kind,seats[0],seats[1],seats[2],seats[3]);
        var tickets=ToTickets(rows);
        var journal=new List<RankedCommittedReadyAnswer>();
        await using(var cmd=new NpgsqlCommand("""
            SELECT revision,account_id,ticket_id,receipt_id,decision,answered_at
            FROM ranked_ready_answers_v1 WHERE reservation_id=@reservation ORDER BY revision
            """,c,tx))
        {
            cmd.Parameters.AddWithValue("reservation",reservation);await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct)) journal.Add(new(r.GetInt32(0),r.GetGuid(1),r.GetGuid(2),r.GetGuid(3),
                (RankedReadyDecision)r.GetInt16(4),r.GetFieldValue<DateTimeOffset>(5)));
        }
        return new(RankedReadyCheck.RestoreCommitted(candidate,reservation,server,fence,lineup,tickets,opened,deadline,
            kind==RankedLineupKind.DuoVs2Solo,journal,expired,revision,status),hash,tickets.Select(t=>t.TicketId).ToArray());
    }
}
