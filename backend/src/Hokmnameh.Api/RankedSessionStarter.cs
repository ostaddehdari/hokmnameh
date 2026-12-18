using Hokmnameh.Core;
using Npgsql;

namespace Hokmnameh.Api;
internal sealed record RankedStartPermit(Guid CandidateId,Guid ReservationId,Guid ServerId,Guid ApprovalEvidenceId,string ReadyPolicyVersion,int ReadyWindowSeconds);
internal sealed record RankedMatchStarted(Guid MatchId,Guid ReservationId,DateTimeOffset StartedAt,string FirstCommitment)
{
    public string Event=>"MATCH_STARTED";
}
internal interface IRankedStartAuthority
{
    // The host independently authorizes this worker and exact versioned Ready
    // policy. The request may identify a reservation but not the roster or policy.
    Task<RankedStartPermit?> ResolveAsync(Guid authenticatedOperator,Guid candidateId,Guid reservationId,CancellationToken ct);
}
internal sealed class RankedSessionStarter(string cs,PostgresMatchStore rankedStore,IRankedStartAuthority authority,TimeProvider clock)
{
    internal async Task<RankedMatchStarted?> StartAsync(Guid actor,Guid candidateId,Guid reservationId,CancellationToken ct=default)
    {
        if(actor==Guid.Empty||candidateId==Guid.Empty||reservationId==Guid.Empty||!rankedStore.IsRankedWorker)return null;
        var permit=await authority.ResolveAsync(actor,candidateId,reservationId,ct);
        if(permit==null||permit.CandidateId!=candidateId||permit.ReservationId!=reservationId||
            permit.ServerId==Guid.Empty||permit.ApprovalEvidenceId==Guid.Empty||
            string.IsNullOrWhiteSpace(permit.ReadyPolicyVersion)||permit.ReadyPolicyVersion.Length>64||
            permit.ReadyWindowSeconds is <1 or >600)return null;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        RankedSessionAllocator.LockCandidate(c,tx,candidateId);
        var stored=RankedSessionAllocator.Read(c,tx,candidateId);
        if(stored==null)return null;
        var allocation=stored.Allocation;
        if(allocation.ReservationId!=reservationId||allocation.ServerId!=permit.ServerId||allocation.RulesetVersion!=ClassicRules.ImmutableId)return null;
        if(allocation.State=="started")
        {
            await using var prior=new NpgsqlCommand("""
                SELECT match_id,reservation_id,started_at,first_commitment FROM ranked_match_starts_v1
                WHERE candidate_id=@candidate AND reservation_id=@reservation AND server_id=@server
                    AND approval_evidence_id=@approval AND ready_policy_version=@policy AND ready_window_seconds=@seconds
                """,c,tx);
            Bind(prior,permit);await using var reader=await prior.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)?Read(reader):null;
        }
        var raw=clock.GetUtcNow().ToUniversalTime();var now=new DateTimeOffset(raw.Ticks-raw.Ticks%10,TimeSpan.Zero);
        if(allocation.State!="prepared"||now>=allocation.ReadyDeadline)return null;
        var ready=await PostgresRankedReadyStore.ReadForAllocationAsync(c,tx,reservationId,ct);
        if(ready==null)return null;
        RankedReadyCandidate? candidate;
        try{candidate=ready.ToAllocatorCandidate(reservationId,ready.Fence,ready.Revision,now);}
        catch(InvalidOperationException){return null;}
        if(candidate==null||candidate.CandidateId!=candidateId||candidate.ServerId!=allocation.ServerId||
            candidate.ReadyDeadline!=allocation.ReadyDeadline||
            !RankedSessionAllocator.ValidateRoster(candidate).SequenceEqual(allocation.Seats))return null;
        await using(var readyPolicy=new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM ranked_ready_reservations_v1 WHERE reservation_id=@reservation
               AND policy_version=@policy AND deadline-opened_at=make_interval(secs=>@seconds))
            """,c,tx))
        {
            readyPolicy.Parameters.AddWithValue("reservation",permit.ReservationId);
            readyPolicy.Parameters.AddWithValue("policy",permit.ReadyPolicyVersion);
            readyPolicy.Parameters.AddWithValue("seconds",permit.ReadyWindowSeconds);
            if(await readyPolicy.ExecuteScalarAsync(ct) is not true)return null;
        }
        var accounts=allocation.Seats.OrderBy(s=>s.Seat).Select(s=>s.AccountId).ToArray();
        // Lock active accounts in the same order as admission and Focus writes.
        await using(var guard=new NpgsqlCommand("""
            SELECT id FROM accounts WHERE id=ANY(@accounts) AND status='active' ORDER BY id FOR UPDATE
            """,c,tx))
        {
            guard.Parameters.AddWithValue("accounts",accounts);await using var r=await guard.ExecuteReaderAsync(ct);
            int n=0;while(await r.ReadAsync(ct))n++;if(n!=4)return null;
        }
        await using(var guard=new NpgsqlCommand("""
            SELECT count(*) FROM ranked_session_allocation_seats_v1 s
            JOIN ranked_active_allocation_claims_v1 a USING(candidate_id,account_id)
            JOIN ranked_queue_claims_v1 q ON q.account_id=s.account_id AND q.ticket_id=s.queue_ticket_id
            JOIN ranked_queue_tickets_v1 t ON t.ticket_id=q.ticket_id AND t.state='reserved' AND t.reservation_id=@reservation
            WHERE s.candidate_id=@candidate
            """,c,tx))
        {
            guard.Parameters.AddWithValue("reservation",reservationId);guard.Parameters.AddWithValue("candidate",candidateId);
            if(await guard.ExecuteScalarAsync(ct) is not long n||n!=4)return null;
        }
        if(await RankedRecoveryGate.IsRestrictedAsync(c,tx,accounts,now,ct))return null;
        // Randomness has no money, rating, queue age, roster or outcome input.
        // A retry checks the stored start above before drawing fresh entropy.
        using var pending=E04Shuffle.CreateRandom(allocation.MatchId,1,ClassicRules.ImmutableId);
        await using(var match=new NpgsqlCommand("""
            INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at)
            VALUES(@m,@rules,'ranked',@at) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            match.Parameters.AddWithValue("m",allocation.MatchId);match.Parameters.AddWithValue("rules",ClassicRules.ImmutableId);
            match.Parameters.AddWithValue("at",now);
            if(await match.ExecuteNonQueryAsync(ct)!=1)return null;
        }
        foreach(var seat in allocation.Seats)
        {
            await using var add=new NpgsqlCommand("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",c,tx);
            add.Parameters.AddWithValue("m",allocation.MatchId);add.Parameters.AddWithValue("a",seat.AccountId);add.Parameters.AddWithValue("s",(short)seat.Seat);
            if(await add.ExecuteNonQueryAsync(ct)!=1)return null;
        }
        if(PostgresRoyalRegistry.FreezeInStartTransaction(c,tx,allocation.MatchId,now)?.Count!=4)return null;
        await using(var start=new NpgsqlCommand("""
            INSERT INTO ranked_match_starts_v1(match_id,candidate_id,reservation_id,server_id,approval_evidence_id,ready_policy_version,
                ready_window_seconds,started_at,first_commitment)
            VALUES(@m,@candidate,@reservation,@server,@approval,@policy,@seconds,@at,@commitment) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            Bind(start,permit);start.Parameters.AddWithValue("m",allocation.MatchId);start.Parameters.AddWithValue("at",now);
            start.Parameters.AddWithValue("commitment",pending.CommitmentHex);
            if(await start.ExecuteNonQueryAsync(ct)!=1)return null;
        }
        await using(var update=new NpgsqlCommand("""
            UPDATE ranked_session_allocations_v1 SET state='started' WHERE candidate_id=@candidate AND state='prepared'
            """,c,tx))
        {
            update.Parameters.AddWithValue("candidate",candidateId);
            if(await update.ExecuteNonQueryAsync(ct)!=1)return null;
        }
        var checkpoint=new RoomCheckpointV1(allocation.MatchId,0,allocation.MatchId.ToString("N")[..8].ToUpperInvariant(),
            "ranked",true,accounts.Select(a=>(Guid?)a).ToArray(),now.AddSeconds(8),1,true);
        rankedStore.SaveRankedStartCheckpoint(c,tx,checkpoint,pending);
        await tx.CommitAsync(ct);
        return new(allocation.MatchId,reservationId,now,pending.CommitmentHex);
    }

    internal async Task<RankedMatchStarted?> ReadOwnAsync(Guid actor,Guid? matchId=null,CancellationToken ct=default)
    {
        if(actor==Guid.Empty)return null;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        var sql="""
            SELECT s.match_id,s.reservation_id,s.started_at,s.first_commitment FROM ranked_match_starts_v1 s
            JOIN ranked_session_allocations_v1 a ON a.candidate_id=s.candidate_id AND a.state='started'
            JOIN match_participants p ON p.match_id=s.match_id AND p.account_id=@a
            JOIN accounts u ON u.id=p.account_id AND u.status='active'
            """;
        sql+=matchId==null?" JOIN ranked_active_allocation_claims_v1 x ON x.candidate_id=s.candidate_id AND x.account_id=@a":
            " WHERE s.match_id=@m";
        await using var cmd=new NpgsqlCommand(sql,c);cmd.Parameters.AddWithValue("a",actor);
        if(matchId is Guid m)cmd.Parameters.AddWithValue("m",m);
        await using var r=await cmd.ExecuteReaderAsync(ct);return await r.ReadAsync(ct)?Read(r):null;
    }
    private static RankedMatchStarted Read(NpgsqlDataReader r)=>new(r.GetGuid(0),r.GetGuid(1),r.GetFieldValue<DateTimeOffset>(2),r.GetString(3));
    private static void Bind(NpgsqlCommand cmd,RankedStartPermit p)
    {
        cmd.Parameters.AddWithValue("candidate",p.CandidateId);cmd.Parameters.AddWithValue("reservation",p.ReservationId);
        cmd.Parameters.AddWithValue("server",p.ServerId);cmd.Parameters.AddWithValue("approval",p.ApprovalEvidenceId);
        cmd.Parameters.AddWithValue("policy",p.ReadyPolicyVersion);cmd.Parameters.AddWithValue("seconds",p.ReadyWindowSeconds);
    }
}
