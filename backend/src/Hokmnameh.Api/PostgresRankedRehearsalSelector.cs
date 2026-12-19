using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal sealed record RankedDryRunResult(int Executed,int Passed,IReadOnlyList<string> Failures);
internal static class RankedRehearsalDryRun
{
    // Deterministic local cases against the actual proposed policy. No client
    // reported pass count. Valid but restrictive policies may yield no match.
    internal static RankedDryRunResult Run(RankedPolicyDraft draft)
    {
        var policy=draft.Build();if(policy==null)return new(0,0,["incomplete_policy"]);
        var failed=new List<string>();int total=0;
        void Check(string name,bool ok){total++;if(!ok)failed.Add(name);}
        var now=new DateTimeOffset(2030,1,1,0,0,0,TimeSpan.Zero);
        var ids=Enumerable.Range(1,4).Select(i=>new Guid(i,0,0,new byte[8])).ToArray();
        var tickets=ids.Select((p,i)=>new RankedQueueTicket(new Guid(101+i,0,0,new byte[8]),p,null,now.AddSeconds(-90),true)).ToArray();
        var tiny=new RankedSkill(0,.000001);var skills=ids.ToDictionary(x=>x,_=>tiny);
        const string region="rehearsal";
        var samples=ids.ToDictionary(x=>x,x=>new RankedNetworkSnapshot(x,region,now,draft.MinimumSamples!.Value,0,0,0));
        var quality=new RankedSkillQuality(draft.SkillVersion!,draft.PerformanceScale!.Value,draft.UncertaintyMultiplier!.Value);
        var e=quality.Estimate(tiny,tiny,tiny,tiny);
        bool eligible=e is { } v&&v.WorstSide<=policy.MaximumForWait(TimeSpan.FromSeconds(90));
        Check("equal_solo_hard_gate",(policy.Select(tickets,skills,samples,region,now) is {Lineup.Kind:RankedLineupKind.Solo4})==eligible);
        var missing=new Dictionary<Guid,RankedNetworkSnapshot>(samples);missing.Remove(ids[0]);
        Check("missing_measurement",policy.Select(tickets,skills,missing,region,now)==null);
        var stale=new Dictionary<Guid,RankedNetworkSnapshot>(samples){[ids[0]]=samples[ids[0]] with{ObservedAt=now.AddSeconds(-draft.NetworkAgeSeconds!.Value-1)}};
        Check("stale_measurement",policy.Select(tickets,skills,stale,region,now)==null);
        var wrongRegion=new Dictionary<Guid,RankedNetworkSnapshot>(samples){[ids[0]]=samples[ids[0]] with{Region="other"}};
        Check("wrong_region",policy.Select(tickets,skills,wrongRegion,region,now)==null);
        var low=new Dictionary<Guid,RankedNetworkSnapshot>(samples){[ids[0]]=samples[ids[0]] with{SampleCount=draft.MinimumSamples!.Value-1}};
        Check("low_sample_count",policy.Select(tickets,skills,low,region,now)==null);
        var rtt=new Dictionary<Guid,RankedNetworkSnapshot>(samples){[ids[0]]=samples[ids[0]] with{RttMs=draft.MaximumRttMs!.Value+1}};
        Check("rtt_ceiling",policy.Select(tickets,skills,rtt,region,now)==null);
        var jitter=new Dictionary<Guid,RankedNetworkSnapshot>(samples){[ids[0]]=samples[ids[0]] with{JitterMs=draft.MaximumJitterMs!.Value+1}};
        Check("jitter_ceiling",policy.Select(tickets,skills,jitter,region,now)==null);
        var loss=new Dictionary<Guid,RankedNetworkSnapshot>(samples){[ids[0]]=samples[ids[0]] with{LossRatio=draft.MaximumLossRatio!.Value+.01}};
        Check("loss_ceiling",policy.Select(tickets,skills,loss,region,now)==null);
        Check("three_humans",policy.Select(tickets.Take(3).ToArray(),skills,samples,region,now)==null);
        var extreme=new Dictionary<Guid,RankedSkill>(skills){[ids[0]]=new(1_000_000,.1)};
        Check("hard_fairness_ceiling",policy.Select(tickets,extreme,samples,region,now)==null);
        var bands=draft.WaitBands!;
        for(int i=0;i<bands.Length;i++)Check("wait_boundary_"+i,policy.MaximumForWait(bands[i].StartsAt)==bands[i].MaximumFavoredSide&&
            bands[i].MaximumFavoredSide<=policy.HardMaximumFavoredSide);
        Check("duo_named_scale",draft.CanFormDuo(tiny,tiny,draft.SkillScale!)&&!draft.CanFormDuo(tiny,tiny,draft.SkillScale!+"-other"));
        var trio=new[]{tickets[0] with{SecondAccountId=ids[1]},tickets[2],tickets[3]};
        bool canMix=eligible&&policy.MixedAfter.HasValue&&policy.MixedAfter<=TimeSpan.FromSeconds(90);
        Check("mixed_wait_policy",(policy.Select(trio,skills,samples,region,now)?.Lineup.Kind==RankedLineupKind.DuoVs2Solo)==canMix);
        Check("mixed_requires_each_consent",policy.Select(trio.Select((x,i)=>i==1?x with{MayMix=false}:x).ToArray(),skills,samples,region,now)==null);
        return new(total,total-failed.Count,failed);
    }
}

internal sealed record RankedRehearsalCursor(DateTimeOffset Age,Guid Ticket);
internal sealed record RankedRehearsalPlacement(Guid ServerId,string SkillScale,TimeSpan ReadyWindow);
internal sealed record RankedRehearsalBinding(long PointerRevision,string PolicyVersion,Guid OperatorId,string Region,Guid CandidateId,RankedRehearsalCursor? After);
internal sealed record RankedRehearsalScan(RankedPolicyRehearsalSnapshot Snapshot,RankedCandidateProposal? Proposal,
    int Considered,bool HasMore,RankedRehearsalCursor? Next);
internal sealed record RankedRehearsalReplay(bool Found,bool Exact,RankedReadyCheck? Check);

// Captures an immutable rehearsal pointer once before filtering the durable
// regional queue. A trusted host certifies the skill scale for the bucket;
// no client skill, region measurement, lineup or server ID is accepted.
internal sealed class PostgresRankedRehearsalSelector(string cs)
{
    private sealed record Member(Guid Ticket,bool Duo,DateTimeOffset Age,bool Mix,Guid? Account,short? Index,
        RankedSkill? Skill,RankedNetworkSnapshot? Network,bool Available);
    internal async Task<RankedRehearsalScan?> ScanAsync(long expectedRevision,string region,RankedRehearsalCursor? after,
        RankedRehearsalPlacement placement,DateTimeOffset now,CancellationToken ct)
    {
        if(expectedRevision<=0||!RankedNetworkPolicy.ValidRegion(region)||placement.ServerId==Guid.Empty||
            placement.ReadyWindow<=TimeSpan.Zero||placement.ReadyWindow>TimeSpan.FromMinutes(10)||placement.ReadyWindow.Ticks%10!=0||
            now.Offset!=TimeSpan.Zero||now.Ticks%10!=0||after is { } cursor&&(cursor.Age.Offset!=TimeSpan.Zero||cursor.Age>now||cursor.Ticket==Guid.Empty))
            return null;
        var snapshot=await new PostgresRankedPolicyRegistry(cs).ReadPointerAsync(ct);
        if(snapshot==null||snapshot.Revision!=expectedRevision)return null;
        var draft=snapshot.Definition;var policy=draft.Build();
        if(policy==null||draft.SkillScale!=placement.SkillScale)return null;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            WITH page AS MATERIALIZED (
                SELECT ticket_id,party_id IS NOT NULL AS duo,enqueued_at,may_mix FROM ranked_queue_tickets_v1
                WHERE state='queued' AND region=@region AND network_policy_version=@network AND enqueued_at<=@now
                  AND (@after IS NULL OR (enqueued_at,ticket_id)>(@after,@ticket))
                ORDER BY enqueued_at,ticket_id LIMIT @limit
            )
            SELECT p.ticket_id,p.duo,p.enqueued_at,p.may_mix,m.account_id,m.member_index,m.skill_mean,m.skill_uncertainty,
                   m.observed_at,m.sample_count,m.rtt_ms,m.jitter_ms,m.loss_ratio,
                   COALESCE(q.account_id IS NOT NULL AND a.status='active' AND x.account_id IS NULL,false)
            FROM page p LEFT JOIN ranked_queue_members_v1 m USING(ticket_id)
            LEFT JOIN ranked_queue_claims_v1 q ON q.ticket_id=p.ticket_id AND q.account_id=m.account_id
            LEFT JOIN accounts a ON a.id=m.account_id
            LEFT JOIN ranked_active_allocation_claims_v1 x ON x.account_id=m.account_id
            ORDER BY p.enqueued_at,p.ticket_id,m.member_index
            """,c);
        cmd.Parameters.AddWithValue("region",region);cmd.Parameters.AddWithValue("network",draft.NetworkVersion!);cmd.Parameters.AddWithValue("now",now);
        cmd.Parameters.Add("after",NpgsqlDbType.TimestampTz).Value=(object?)after?.Age??DBNull.Value;
        cmd.Parameters.Add("ticket",NpgsqlDbType.Uuid).Value=(object?)after?.Ticket??DBNull.Value;
        cmd.Parameters.AddWithValue("limit",RankedCandidateSelection.BatchLimit+1);
        var rows=new List<Member>();
        await using(var r=await cmd.ExecuteReaderAsync(ct))
            while(await r.ReadAsync(ct))
            {
                var id=r.IsDBNull(4)?(Guid?)null:r.GetGuid(4);
                rows.Add(new(r.GetGuid(0),r.GetBoolean(1),r.GetFieldValue<DateTimeOffset>(2),r.GetBoolean(3),id,
                    id.HasValue?r.GetInt16(5):null,id.HasValue?new RankedSkill(r.GetDouble(6),r.GetDouble(7)):null,
                    id.HasValue?new RankedNetworkSnapshot(id.Value,region,r.GetFieldValue<DateTimeOffset>(8),r.GetInt32(9),
                        r.GetDouble(10),r.GetDouble(11),r.GetDouble(12)):null,r.GetBoolean(13)));
            }
        var grouped=rows.GroupBy(x=>x.Ticket).ToArray();var page=grouped.Take(RankedCandidateSelection.BatchLimit).ToArray();
        var tickets=new List<RankedQueueTicket>();var skills=new Dictionary<Guid,RankedSkill>();var network=new Dictionary<Guid,RankedNetworkSnapshot>();
        foreach(var group in page)
        {
            var members=group.ToArray();var first=members[0];
            if(members.Length!=(first.Duo?2:1)||members.Where((x,i)=>x.Index!=i||!x.Available||x.Account==null||x.Skill==null||x.Network==null).Any())continue;
            if(first.Duo&&!draft.CanFormDuo(members[0].Skill!.Value,members[1].Skill!.Value,placement.SkillScale))continue;
            if(members.Any(x=>skills.ContainsKey(x.Account!.Value)))return null;
            foreach(var m in members){skills.Add(m.Account!.Value,m.Skill!.Value);network.Add(m.Account.Value,m.Network!.Value);}
            tickets.Add(new(first.Ticket,first.Account!.Value,first.Duo?members[1].Account:null,first.Age,first.Mix));
        }
        var selected=policy.Select(tickets,skills,network,region,now);
        var last=page.LastOrDefault()?.First();bool more=grouped.Length>page.Length;
        return new(snapshot,selected,page.Length,more,more&&last!=null?new(last.Age,last.Ticket):null);
    }

    internal async Task<RankedRehearsalReplay> ReplayAsync(Guid reservationId,long revision,Guid actor,string region,Guid candidate,
        RankedRehearsalCursor? after,CancellationToken ct)
    {
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT pointer_revision,operator_id,region,candidate_id,cursor_age,cursor_ticket FROM ranked_policy_rehearsal_reservations_v1
            WHERE reservation_id=@id
            """,c);
        cmd.Parameters.AddWithValue("id",reservationId);
        bool exact;
        await using(var r=await cmd.ExecuteReaderAsync(ct))
        {
            if(!await r.ReadAsync(ct))return new(false,false,null);
            exact=r.GetInt64(0)==revision&&r.GetGuid(1)==actor&&r.GetString(2)==region&&r.GetGuid(3)==candidate&&
                (r.IsDBNull(4)?(DateTimeOffset?)null:r.GetFieldValue<DateTimeOffset>(4))==after?.Age&&
                (r.IsDBNull(5)?(Guid?)null:r.GetGuid(5))==after?.Ticket;
        }
        return new(true,exact,exact?await new PostgresRankedReadyStore(cs).ReadInternalAsync(reservationId,ct):null);
    }
}
