using System.Data;
using Npgsql;

namespace Hokmnameh.Api;

internal sealed record RankedPlayerReadyStatus(string Status,int Revision,int ReadyCount,DateTimeOffset Deadline,bool OwnAnswered,bool CanAnswer);
internal sealed record RankedPlayerQueueStatus(string State,Guid? TicketId,Guid? ReservationId,DateTimeOffset? EnqueuedAt,
    int PartySize,bool CanCancel,RankedPlayerReadyStatus? Ready,DateTimeOffset? NetworkObservedAt,double NetworkRttMs);
internal sealed record RankedPlayerSeasonStatus(string SeasonId,DateTimeOffset StartsAt,DateTimeOffset EndsBefore,string PolicyVersion,
    int Cups,long LadderVersion,bool HasCups,long SettledMatches,long Wins);
internal sealed record RankedPlayerPartyStatus(Guid PartyId,long Version,bool IsLeader,bool HasPartner,bool InvitePending,DateTimeOffset? InviteExpires,
    bool CanInvite,bool CanQueue,bool CanLeave);
internal sealed record RankedPlayerInviteStatus(Guid PartyId,Guid InviteId,long Version,DateTimeOffset ExpiresAt);
internal sealed record RankedPlayerStatus(Guid AccountId,DateTimeOffset ServerTime,RankedPlayerQueueStatus Queue,
    string? ProfileLeagueId,long ProfileLeagueVersion,RankedPlayerSeasonStatus? CurrentSeason,RankedPlayerSeasonStatus[] RecentSeasons,
    bool DuoEnabled,RankedPlayerPartyStatus? Party,RankedPlayerInviteStatus[] Invitations);

// Own-account only, read-only, repeatable read: no admin KPI, other players,
// hidden skill, cohort or payment fields. No seasonal threshold is invented.
internal sealed class RankedPlayerStatusStore(string cs)
{
    internal async Task<RankedPlayerStatus?> ReadAsync(Guid actor,DateTimeOffset now,bool duoEnabled,CancellationToken ct=default)
    {
        if(actor==Guid.Empty||now.Offset!=TimeSpan.Zero||now.Ticks%10!=0)return null;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
        await using(var ro=new NpgsqlCommand("SET TRANSACTION READ ONLY",c,tx))await ro.ExecuteNonQueryAsync(ct);
        string? badge=null;long badgeRevision=0;
        await using(var acc=new NpgsqlCommand("""
            SELECT l.league_id,l.version FROM accounts a
            LEFT JOIN player_league_v1 l ON l.account_id=a.id
            WHERE a.id=@a AND a.status='active'
            """,c,tx))
        {
            acc.Parameters.AddWithValue("a",actor);await using var r=await acc.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct))return null;
            if(!r.IsDBNull(0)){badge=r.GetString(0);badgeRevision=r.GetInt64(1);}
        }
        RankedPlayerQueueStatus queue=new("idle",null,null,null,0,false,null,null,0);
        await using(var q=new NpgsqlCommand("""
            SELECT t.state,t.ticket_id,t.reservation_id,t.enqueued_at,
              (SELECT count(*) FROM ranked_queue_members_v1 m WHERE m.ticket_id=t.ticket_id)::int,
              alloc.state,r.status,r.revision,r.deadline,
              (SELECT count(*) FROM ranked_ready_answers_v1 a WHERE a.reservation_id=r.reservation_id AND a.decision=0)::int,
              EXISTS(SELECT 1 FROM ranked_ready_answers_v1 a WHERE a.reservation_id=r.reservation_id AND a.account_id=@a),
              EXISTS(SELECT 1 FROM ranked_ready_members_v1 m WHERE m.reservation_id=r.reservation_id AND m.account_id=@a AND m.ticket_id=t.ticket_id),
              own.observed_at,own.rtt_ms
            FROM ranked_queue_claims_v1 claim JOIN ranked_queue_tickets_v1 t USING(ticket_id)
            JOIN ranked_queue_members_v1 own ON own.ticket_id=t.ticket_id AND own.account_id=claim.account_id
            LEFT JOIN ranked_active_allocation_claims_v1 x ON x.account_id=claim.account_id
            LEFT JOIN ranked_session_allocations_v1 alloc ON alloc.candidate_id=x.candidate_id
            LEFT JOIN ranked_ready_reservations_v1 r ON r.reservation_id=t.reservation_id
            WHERE claim.account_id=@a
            """,c,tx))
        {
            q.Parameters.AddWithValue("a",actor);await using var r=await q.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct))
            {
                var state=r.GetString(0);var ticket=r.GetGuid(1);Guid? reservation=r.IsDBNull(2)?null:r.GetGuid(2);
                var enqueued=r.GetFieldValue<DateTimeOffset>(3);int size=r.GetInt32(4);
                string? allocated=r.IsDBNull(5)?null:r.GetString(5);
                if(size is <1 or >2||state is not("queued" or "reserved")||
                    state=="queued"&&(reservation.HasValue||allocated!=null)||
                    state=="reserved"&&(!reservation.HasValue||r.IsDBNull(6)||!r.GetBoolean(11)))return null;
                if(allocated!=null)
                {
                    if(allocated is not("prepared" or "return_pending" or "started"))return null;
                    state=allocated=="prepared"?"prepared_no_start":allocated;
                }
                RankedPlayerReadyStatus? ready=null;
                if(reservation.HasValue)
                {
                    int status=r.GetInt16(6),revision=r.GetInt32(7),count=r.GetInt32(9);
                    if(status is <0 or >3||revision is <0 or >5||count is <0 or >4||
                        (status==(int)RankedReadyStatus.AllReady&&count!=4)||(status is 0 or 2)&&count==4)return null;
                    var deadline=r.GetFieldValue<DateTimeOffset>(8);bool answered=r.GetBoolean(10);
                    ready=new(((RankedReadyStatus)status).ToString(),revision,count,deadline,answered,
                        state=="reserved"&&status==(int)RankedReadyStatus.Pending&&!answered&&deadline>now);
                }
                queue=new(state,ticket,reservation,enqueued,size,state=="queued",ready,
                    r.GetFieldValue<DateTimeOffset>(12),r.GetDouble(13));
                if(await r.ReadAsync(ct))return null;
            }
        }
        RankedPlayerPartyStatus? party=null;var invites=new List<RankedPlayerInviteStatus>(5);
        if(duoEnabled)
        {
            await using(var p=new NpgsqlCommand("""
                SELECT p.party_id,p.party_version,p.leader_id=@a,p.partner_id IS NOT NULL,
                    p.invite_expires,p.closed
                FROM ranked_duo_members_v1 m JOIN ranked_duo_parties_v1 p USING(party_id)
                WHERE m.account_id=@a AND (@a=p.leader_id OR @a=p.partner_id)
                """,c,tx))
            {
                p.Parameters.AddWithValue("a",actor);await using var r=await p.ExecuteReaderAsync(ct);
                if(await r.ReadAsync(ct))
                {
                    if(r.GetBoolean(5))return null;
                    var expires=r.IsDBNull(4)?(DateTimeOffset?)null:r.GetFieldValue<DateTimeOffset>(4);
                    bool pending=expires>now,leader=r.GetBoolean(2),partner=r.GetBoolean(3);
                    party=new(r.GetGuid(0),r.GetInt64(1),leader,partner,pending,pending?expires:null,
                        leader&&!partner&&!pending&&queue.State=="idle",
                        leader&&partner&&queue.State=="idle",queue.State is "idle" or "queued");
                }
            }
            if(party==null&&queue.State=="idle")
            {
                await using var invitation=new NpgsqlCommand("""
                    SELECT party_id,invite_id,party_version,invite_expires FROM ranked_duo_parties_v1
                    WHERE invitee=@a AND invite_expires>@now AND NOT closed AND partner_id IS NULL
                    ORDER BY invite_expires,party_id LIMIT 5
                    """,c,tx);
                invitation.Parameters.AddWithValue("a",actor);invitation.Parameters.AddWithValue("now",now);
                await using var row=await invitation.ExecuteReaderAsync(ct);
                while(await row.ReadAsync(ct))invites.Add(new(row.GetGuid(0),row.GetGuid(1),row.GetInt64(2),row.GetFieldValue<DateTimeOffset>(3)));
            }
        }
        var quarter=RankedSeasonPolicy.WindowContaining(now);
        RankedPlayerSeasonStatus? current=null;var past=new List<RankedPlayerSeasonStatus>(4);
        await using(var seasons=new NpgsqlCommand("""
            SELECT s.season_id,s.starts_at,s.ends_before,s.policy_version,l.cups,l.version,
              (SELECT count(*) FROM ranked_rating_history_v1 h
                JOIN ranked_settlement_batches_v1 b ON b.match_id=h.match_id AND b.result_id=h.result_id
                JOIN recorded_matches m ON m.id=h.match_id AND m.game_mode='ranked' AND m.ended_at IS NOT NULL AND m.winning_team IS NOT NULL
                JOIN match_participants p ON p.match_id=h.match_id AND p.account_id=h.account_id
                WHERE h.season_id=s.season_id AND h.account_id=@a),
              (SELECT count(*) FROM ranked_rating_history_v1 h
                JOIN ranked_settlement_batches_v1 b ON b.match_id=h.match_id AND b.result_id=h.result_id
                JOIN recorded_matches m ON m.id=h.match_id AND m.game_mode='ranked' AND m.ended_at IS NOT NULL AND m.winning_team IS NOT NULL
                JOIN match_participants p ON p.match_id=h.match_id AND p.account_id=h.account_id
                WHERE h.season_id=s.season_id AND h.account_id=@a AND p.seat%2=m.winning_team)
            FROM ranked_rating_seasons_v1 s
            LEFT JOIN ranked_rating_ladders_v1 l ON l.season_id=s.season_id AND l.account_id=@a
            WHERE s.season_id=@current OR (s.ends_before<=@now AND l.account_id IS NOT NULL)
            ORDER BY s.starts_at DESC LIMIT 5
            """,c,tx))
        {
            seasons.Parameters.AddWithValue("a",actor);seasons.Parameters.AddWithValue("current",quarter.Id);seasons.Parameters.AddWithValue("now",now);
            await using var r=await seasons.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))
            {
                var row=new RankedPlayerSeasonStatus(r.GetString(0),r.GetFieldValue<DateTimeOffset>(1),r.GetFieldValue<DateTimeOffset>(2),
                    r.GetString(3),r.IsDBNull(4)?0:r.GetInt32(4),r.IsDBNull(5)?0:r.GetInt64(5),!r.IsDBNull(4),r.GetInt64(6),r.GetInt64(7));
                if(row.SeasonId==quarter.Id)current=row;else if(past.Count<4)past.Add(row);
            }
        }
        await tx.CommitAsync(ct);
        return new(actor,now,queue,badge,badgeRevision,current,past.ToArray(),duoEnabled,party,invites.ToArray());
    }
}
