using Npgsql;
using NpgsqlTypes;
using System.Security.Cryptography;
using System.Text.Json;

namespace Hokmnameh.Api;

internal enum RankedQueueWrite { Appended, AlreadyRecorded, AdmissionRejected, NetworkRejected, Conflict }
internal enum RankedPartyOperation { Invite, Accept, Decline, Leave }
internal sealed record RankedPartyCommand(RankedPartyOperation Operation,Guid Actor,long ExpectedVersion,
    Guid? Invitee=null,Guid? InviteId=null,TimeSpan? ValidFor=null);

internal sealed record RankedQueueOwnState(Guid TicketId,Guid? ReservationId,string State,
    DateTimeOffset EnqueuedAt,int PartySize);

// Internal durable pre-Ready queue. Callers must establish authenticated identity, server
// measurements, reputation, rating and session before entering. No public ranked activation.
// Allocation/Ready transfer is intentionally not wired; queue tickets remain queued/cancelled.
internal sealed class PostgresRankedQueueStore(string connectionString)
{
    public async Task<RankedDuoParty?> CreatePartyAsync(Guid partyId,Guid authenticatedLeader,DateTimeOffset now,
        CancellationToken ct=default)
    {
        var party=RankedDuoParty.Create(partyId,authenticatedLeader,now);
        await using var c=new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        if(!await LockAccounts(c,tx,[authenticatedLeader],true,ct)||
            await HasAllocation(c,tx,[authenticatedLeader],ct)||
            await HasClaimElsewhere(c,tx,[authenticatedLeader],null,ct)) return null;
        if(!await SaveParty(c,tx,party.Snapshot(),true,ct)) return null;
        if(!await InsertMember(c,tx,partyId,authenticatedLeader,ct)) return null;
        await tx.CommitAsync(ct);return party;
    }

    // Invitation ID and membership are scoped to the authenticated actor.
    internal async Task<RankedDuoParty?> ReadPartyForActorAsync(Guid partyId,Guid actor,DateTimeOffset now,CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var party=await ReadParty(c,tx,partyId,ct);await tx.CommitAsync(ct);
        if(party==null)return null;
        var s=party.Snapshot();
        return s.LeaderId==actor||s.PartnerId==actor||(s.Invitee==actor&&s.InviteExpires>now)?party:null;
    }

    public async Task<RankedDuoParty?> ApplyPartyAsync(Guid partyId,RankedPartyCommand command,DateTimeOffset now,
        CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var prior=await ReadParty(c,tx,partyId,ct);
        if(prior is null) return null;
        RankedDuoParty next;
        try
        {
            next=command.Operation switch
            {
                RankedPartyOperation.Invite=>prior.Invite(command.Actor,command.ExpectedVersion,
                    command.Invitee??Guid.Empty,command.InviteId??Guid.Empty,now,command.ValidFor??TimeSpan.Zero),
                RankedPartyOperation.Accept or RankedPartyOperation.Decline=>prior.AnswerInvite(command.Actor,
                    command.ExpectedVersion,command.InviteId??Guid.Empty,command.Operation==RankedPartyOperation.Accept,now),
                RankedPartyOperation.Leave=>prior.Leave(command.Actor,command.ExpectedVersion,now),
                _=>throw new InvalidOperationException("Invalid Party operation.")
            };
        }
        catch(InvalidOperationException){return null;}
        Guid[] affected=new[]{prior.LeaderId,prior.PartnerId??Guid.Empty,next.PartnerId??Guid.Empty,
            command.Operation==RankedPartyOperation.Invite?command.Invitee??Guid.Empty:Guid.Empty}
            .Where(x=>x!=Guid.Empty).Distinct().Order().ToArray();
        if(!await LockAccounts(c,tx,affected,false,ct)) return null;
        // Do not mutate an already allocated group; admission transfer/Ready persistence
        // will require a separate transactionally fenced path.
        if(await HasAllocation(c,tx,affected,ct)) return null;
        if(next.PartnerId is Guid partner && partner!=prior.PartnerId &&
            await HasClaimElsewhere(c,tx,[partner],partyId,ct)) return null;
        // Hold any active ticket row so reservation and Party mutation cannot cross.
        await using(var active=new NpgsqlCommand("""
            SELECT state FROM ranked_queue_tickets_v1 WHERE party_id=@party AND state IN ('queued','reserved')
            ORDER BY ticket_id FOR UPDATE
            """,c,tx))
        {
            active.Parameters.AddWithValue("party",partyId);await using var r=await active.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct)) if(r.GetString(0)=="reserved") return null;
        }
        await using(var cancel=new NpgsqlCommand("""
            WITH cancelled AS (
              UPDATE ranked_queue_tickets_v1 SET state='cancelled'
              WHERE party_id=@party AND state='queued' RETURNING ticket_id
            )
            DELETE FROM ranked_queue_claims_v1 q USING cancelled x WHERE q.ticket_id=x.ticket_id
            """,c,tx))
        {
            cancel.Parameters.AddWithValue("party",partyId);await cancel.ExecuteNonQueryAsync(ct);
        }
        if(!await SaveParty(c,tx,next.Snapshot(),false,ct)) return null;
        await using(var clear=new NpgsqlCommand("DELETE FROM ranked_duo_members_v1 WHERE party_id=@party",c,tx))
        {clear.Parameters.AddWithValue("party",partyId);await clear.ExecuteNonQueryAsync(ct);}
        if(!next.Closed)
        {
            if(!await InsertMember(c,tx,partyId,next.LeaderId,ct)) return null;
            if(next.PartnerId is Guid member&&!await InsertMember(c,tx,partyId,member,ct)) return null;
        }
        await tx.CommitAsync(ct);return next;
    }

    public async Task<RankedQueueWrite> EnqueueAsync(Guid authenticatedActor,Guid ticketId,Guid? partyId,long? partyVersion,
        IReadOnlyList<RankedAdmissionSubject> subjects,IReadOnlyList<RankedNetworkSnapshot> measurements,
        RankedNetworkPolicy networkPolicy,string region,DateTimeOffset now,CancellationToken ct=default)
    {
        if(subjects.Count is <1 or >2||subjects.Count!=measurements.Count||
            subjects.Select(s=>s.AccountId).Distinct().Count()!=subjects.Count||
            (partyId.HasValue!=partyVersion.HasValue)||subjects.Count!=(partyId.HasValue?2:1)||
            now.Ticks%10!=0) return RankedQueueWrite.AdmissionRejected;
        var ordered=subjects.ToArray();
        var byAccount=new Dictionary<Guid,RankedNetworkSnapshot>();
        foreach(var s in measurements) if(!byAccount.TryAdd(s.AccountId,s)) return RankedQueueWrite.NetworkRejected;
        foreach(var s in ordered)
            if(!byAccount.TryGetValue(s.AccountId,out var measurement)||
                networkPolicy.Check(s.AccountId,measurement,region,now)!=RankedNetworkResult.Eligible)
                return RankedQueueWrite.NetworkRejected;

        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        RankedQueueTicket? ticket;
        if(partyId is Guid id)
        {
            var party=await ReadParty(c,tx,id,ct);
            if(party is null||RankedQueueAdmission.TryCreateDuo(party,partyVersion!.Value,authenticatedActor,
                ordered[0],ordered[1],ticketId,now,out var binding)!=RankedAdmissionResult.Allowed)
                return RankedQueueWrite.AdmissionRejected;
            ticket=binding!.Ticket;
        }
        else
        {
            if(RankedQueueAdmission.TryCreateSolo(authenticatedActor,ordered[0],ticketId,now,out ticket)!=RankedAdmissionResult.Allowed)
                return RankedQueueWrite.AdmissionRejected;
        }
        var ids=ordered.Select(x=>x.AccountId).Order().ToArray();
        if(!await LockAccounts(c,tx,ids,true,ct)||await HasAllocation(c,tx,ids,ct)) return RankedQueueWrite.Conflict;
        if(await RankedRecoveryGate.IsRestrictedAsync(c,tx,ids,now,ct))return RankedQueueWrite.AdmissionRejected;
        var fingerprint=SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            ticket,partyId,partyVersion,region,networkPolicy.Version,subjects=ordered,
            measurements=ordered.Select(s=>byAccount[s.AccountId]).ToArray()
        }));
        await using(var prior=new NpgsqlCommand("SELECT state,fingerprint FROM ranked_queue_tickets_v1 WHERE ticket_id=@ticket FOR UPDATE",c,tx))
        {
            prior.Parameters.AddWithValue("ticket",ticketId);
            await using var r=await prior.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct))
                return r.GetString(0)=="queued"&&CryptographicOperations.FixedTimeEquals((byte[])r.GetValue(1),fingerprint)
                    ?RankedQueueWrite.AlreadyRecorded:RankedQueueWrite.Conflict;
        }
        if(await HasClaimElsewhere(c,tx,ids,partyId,ct)) return RankedQueueWrite.Conflict;
        await using(var add=new NpgsqlCommand("""
            INSERT INTO ranked_queue_tickets_v1(ticket_id,party_id,party_version,enqueued_at,may_mix,region,network_policy_version,state,fingerprint)
            VALUES(@ticket,@party,@version,@now,@mix,@region,@policy,'queued',@fingerprint) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            add.Parameters.AddWithValue("ticket",ticketId);
            add.Parameters.Add("party",NpgsqlDbType.Uuid).Value=(object?)partyId??DBNull.Value;
            add.Parameters.Add("version",NpgsqlDbType.Bigint).Value=(object?)partyVersion??DBNull.Value;
            add.Parameters.AddWithValue("now",now);add.Parameters.AddWithValue("mix",ticket!.MayMix);
            add.Parameters.AddWithValue("region",region);add.Parameters.AddWithValue("policy",networkPolicy.Version);
            add.Parameters.AddWithValue("fingerprint",fingerprint);
            if(await add.ExecuteNonQueryAsync(ct)!=1) return RankedQueueWrite.Conflict;
        }
        for(short i=0;i<ordered.Length;i++)
        {
            var subject=ordered[i];var measurement=byAccount[subject.AccountId];var skill=subject.Skill!.Value;
            await using var add=new NpgsqlCommand("""
                INSERT INTO ranked_queue_members_v1(ticket_id,account_id,member_index,skill_mean,skill_uncertainty,
                  observed_at,sample_count,rtt_ms,jitter_ms,loss_ratio)
                VALUES(@ticket,@account,@index,@mean,@uncertainty,@observed,@samples,@rtt,@jitter,@loss);
                INSERT INTO ranked_queue_claims_v1(account_id,ticket_id) VALUES(@account,@ticket) ON CONFLICT DO NOTHING
                """,c,tx);
            add.Parameters.AddWithValue("ticket",ticketId);add.Parameters.AddWithValue("account",subject.AccountId);
            add.Parameters.AddWithValue("index",i);add.Parameters.AddWithValue("mean",skill.Mean);
            add.Parameters.AddWithValue("uncertainty",skill.Uncertainty);add.Parameters.AddWithValue("observed",measurement.ObservedAt);
            add.Parameters.AddWithValue("samples",measurement.SampleCount);add.Parameters.AddWithValue("rtt",measurement.RttMs);
            add.Parameters.AddWithValue("jitter",measurement.JitterMs);add.Parameters.AddWithValue("loss",measurement.LossRatio);
            if(await add.ExecuteNonQueryAsync(ct)!=2) return RankedQueueWrite.Conflict;
        }
        await tx.CommitAsync(ct);return RankedQueueWrite.Appended;
    }

    // Subject-only projection from one database statement. Prepared is not
    // a live match; do not expose a MatchId, peers, skill or network evidence.
    internal async Task<RankedQueueOwnState?> ReadOwnAsync(Guid account,CancellationToken ct=default)
    {
        if(account==Guid.Empty)return null;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var q=new NpgsqlCommand("""
            SELECT t.ticket_id,t.reservation_id,
                CASE WHEN a.state='prepared' THEN 'prepared_no_start'
                     WHEN a.state='return_pending' THEN 'return_pending' WHEN a.state='started' THEN 'started' ELSE t.state END,
                t.enqueued_at,(SELECT count(*) FROM ranked_queue_members_v1 m WHERE m.ticket_id=t.ticket_id)
            FROM ranked_queue_claims_v1 q JOIN ranked_queue_tickets_v1 t USING(ticket_id)
            JOIN accounts u ON u.id=q.account_id AND u.status='active'
            LEFT JOIN ranked_active_allocation_claims_v1 x ON x.account_id=q.account_id
            LEFT JOIN ranked_session_allocations_v1 a ON a.candidate_id=x.candidate_id
            WHERE q.account_id=@account AND t.state IN ('queued','reserved')
            """,c);
        q.Parameters.AddWithValue("account",account);
        await using var r=await q.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct))return null;
        var state=new RankedQueueOwnState(r.GetGuid(0),r.IsDBNull(1)?null:r.GetGuid(1),r.GetString(2),
            r.GetFieldValue<DateTimeOffset>(3),(int)r.GetInt64(4));
        if(await r.ReadAsync(ct)||state.PartySize is <1 or >2)return null;
        return state;
    }

    // Internal cancellation before Ready. Whole Duo only; the caller must be a member.
    public async Task<bool> CancelQueuedAsync(Guid authenticatedAccount,Guid ticketId,CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            WITH cancelled AS (
              UPDATE ranked_queue_tickets_v1 t SET state='cancelled' WHERE t.ticket_id=@ticket AND t.state='queued'
                AND EXISTS(SELECT 1 FROM ranked_queue_members_v1 m WHERE m.ticket_id=t.ticket_id AND m.account_id=@account)
              RETURNING ticket_id
            ) DELETE FROM ranked_queue_claims_v1 q USING cancelled x WHERE q.ticket_id=x.ticket_id
            """,c,tx);
        cmd.Parameters.AddWithValue("ticket",ticketId);cmd.Parameters.AddWithValue("account",authenticatedAccount);
        var count=await cmd.ExecuteNonQueryAsync(ct);
        if(count is not(1 or 2)) return false;
        await tx.CommitAsync(ct);return true;
    }

    private static async Task<bool> LockAccounts(NpgsqlConnection c,NpgsqlTransaction tx,Guid[] accounts,bool active,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT id,status FROM accounts WHERE id=ANY(@ids) ORDER BY id FOR UPDATE",c,tx);
        cmd.Parameters.AddWithValue("ids",accounts);
        await using var r=await cmd.ExecuteReaderAsync(ct);int n=0;
        while(await r.ReadAsync(ct)){if(active&&r.GetString(1)!="active") return false;n++;}
        return n==accounts.Length;
    }

    private static async Task<bool> HasAllocation(NpgsqlConnection c,NpgsqlTransaction tx,Guid[] accounts,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT 1 FROM ranked_active_allocation_claims_v1 WHERE account_id=ANY(@ids) LIMIT 1",c,tx);
        cmd.Parameters.AddWithValue("ids",accounts);return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    // Existing Party membership is allowed only for the same group. Queue claims
    // are exclusive even for the same Party (except the exact receipt path above).
    private static async Task<bool> HasClaimElsewhere(NpgsqlConnection c,NpgsqlTransaction tx,Guid[] accounts,Guid? party,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("""
            SELECT 1 FROM ranked_queue_claims_v1 WHERE account_id=ANY(@ids)
            UNION ALL SELECT 1 FROM ranked_duo_members_v1 WHERE account_id=ANY(@ids) AND party_id IS DISTINCT FROM @party LIMIT 1
            """,c,tx);
        cmd.Parameters.AddWithValue("ids",accounts);cmd.Parameters.Add("party",NpgsqlDbType.Uuid).Value=(object?)party??DBNull.Value;
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> InsertMember(NpgsqlConnection c,NpgsqlTransaction tx,Guid party,Guid account,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("""
            INSERT INTO ranked_duo_members_v1(account_id,party_id) VALUES(@account,@party) ON CONFLICT DO NOTHING
            """,c,tx);cmd.Parameters.AddWithValue("account",account);cmd.Parameters.AddWithValue("party",party);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }

    private static async Task<RankedDuoParty?> ReadParty(NpgsqlConnection c,NpgsqlTransaction tx,Guid party,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("""
            SELECT leader_id,partner_id,party_version,closed,invite_id,invitee,invite_expires,updated_at
            FROM ranked_duo_parties_v1 WHERE party_id=@party FOR UPDATE
            """,c,tx);cmd.Parameters.AddWithValue("party",party);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return null;
        return RankedDuoParty.RestoreCommitted(new(party,r.GetGuid(0),r.IsDBNull(1)?null:r.GetGuid(1),r.GetInt64(2),r.GetBoolean(3),
            r.IsDBNull(4)?null:r.GetGuid(4),r.IsDBNull(5)?null:r.GetGuid(5),r.IsDBNull(6)?null:r.GetFieldValue<DateTimeOffset>(6),r.GetFieldValue<DateTimeOffset>(7)));
    }

    private static async Task<bool> SaveParty(NpgsqlConnection c,NpgsqlTransaction tx,RankedDuoState s,bool create,CancellationToken ct)
    {
        if(s.UpdatedAt.Ticks%10!=0||s.InviteExpires is { } end&&end.Ticks%10!=0) return false;
        var sql=create?"""
            INSERT INTO ranked_duo_parties_v1(party_id,leader_id,partner_id,party_version,closed,invite_id,invitee,invite_expires,updated_at)
            VALUES(@party,@leader,@partner,@version,@closed,@invite,@invitee,@expires,@now) ON CONFLICT DO NOTHING
            """:"""
            UPDATE ranked_duo_parties_v1 SET partner_id=@partner,party_version=@version,closed=@closed,
              invite_id=@invite,invitee=@invitee,invite_expires=@expires,updated_at=@now
            WHERE party_id=@party AND leader_id=@leader AND party_version=@version-1
            """;
        await using var cmd=new NpgsqlCommand(sql,c,tx);
        cmd.Parameters.AddWithValue("party",s.PartyId);cmd.Parameters.AddWithValue("leader",s.LeaderId);
        cmd.Parameters.Add("partner",NpgsqlDbType.Uuid).Value=(object?)s.PartnerId??DBNull.Value;
        cmd.Parameters.AddWithValue("version",s.Version);cmd.Parameters.AddWithValue("closed",s.Closed);
        cmd.Parameters.Add("invite",NpgsqlDbType.Uuid).Value=(object?)s.InviteId??DBNull.Value;
        cmd.Parameters.Add("invitee",NpgsqlDbType.Uuid).Value=(object?)s.Invitee??DBNull.Value;
        cmd.Parameters.Add("expires",NpgsqlDbType.TimestampTz).Value=(object?)s.InviteExpires??DBNull.Value;
        cmd.Parameters.AddWithValue("now",s.UpdatedAt);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
}
