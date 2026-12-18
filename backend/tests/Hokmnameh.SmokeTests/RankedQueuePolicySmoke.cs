using Hokmnameh.Api;
using Hokmnameh.Core;
using Npgsql;

internal static class RankedQueuePolicySmoke
{
    private static RankedAdmissionSubject Subject(Guid id)=>new(id,true,true,true,false,new RankedSkill(100,0.25),RankedParticipation.None,true);
    private static RankedNetworkSnapshot Sample(Guid id,DateTimeOffset now)=>new(id,"fixture",now.AddSeconds(-1),10,40,5,0.01);
    private static RankedNetworkPolicy Network()=>new("synthetic-net-v1",TimeSpan.FromSeconds(30),5,80,20,0.03);

    internal static void Run(Action<bool,string> assert)
    {
        var now=new DateTimeOffset(2030,1,1,0,0,0,TimeSpan.Zero);
        var players=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        var sample=Sample(players[0],now);var net=Network();
        assert(net.Check(players[0],sample,"fixture",now)==RankedNetworkResult.Eligible &&
            net.Check(players[0],sample with {RttMs=81},"fixture",now)==RankedNetworkResult.RttRejected &&
            net.Check(players[0],sample with {JitterMs=21},"fixture",now)==RankedNetworkResult.JitterRejected &&
            net.Check(players[0],sample with {LossRatio=0.031},"fixture",now)==RankedNetworkResult.LossRejected &&
            net.Check(players[0],sample with {ObservedAt=now.AddSeconds(-31)},"fixture",now)==RankedNetworkResult.Stale &&
            net.Check(players[0],sample with {Region="other"},"fixture",now)==RankedNetworkResult.RegionMismatch &&
            net.Check(players[0],sample with {SampleCount=4},"fixture",now)==RankedNetworkResult.MissingOrInvalid &&
            net.Check(players[0],sample with {RttMs=double.NaN},"fixture",now)==RankedNetworkResult.MissingOrInvalid,
            "independent RTT jitter loss freshness region sample gates");
        RankedWaitBand[] bands=[new(TimeSpan.Zero,.55),new(TimeSpan.FromSeconds(20),.56),
            new(TimeSpan.FromSeconds(45),.58),new(TimeSpan.FromSeconds(90),.60)];
        var skill=new RankedSkillQuality("synthetic-skill-v1",100,1);
        var policy=new RankedMatchPolicy("synthetic-wait-v1",skill,net,bands,.60,TimeSpan.FromSeconds(45));
        assert(policy.MaximumForWait(TimeSpan.FromSeconds(19))==.55 &&
            policy.MaximumForWait(TimeSpan.FromSeconds(20))==.56 &&
            policy.MaximumForWait(TimeSpan.FromSeconds(44))==.56 &&
            policy.MaximumForWait(TimeSpan.FromSeconds(45))==.58 &&
            policy.MaximumForWait(TimeSpan.FromSeconds(89))==.58 &&
            policy.MaximumForWait(TimeSpan.FromSeconds(90))==.60 &&
            policy.MaximumForWait(TimeSpan.FromDays(1))==.60,"explicit four wait bands no hard-limit relaxation");
        var map=players.ToDictionary(x=>x, x=>Subject(x).Skill!.Value);
        var samples=players.ToDictionary(x=>x,x=>Sample(x,now));
        var tickets=players.Select(x=>new RankedQueueTicket(Guid.NewGuid(),x,null,now.AddMinutes(-3),true)).ToArray();
        assert(policy.Select(tickets,map,samples,"fixture",now)?.Lineup.Kind==RankedLineupKind.Solo4,
            "four solo candidate under bounded policy");
        var duo=new RankedQueueTicket(Guid.NewGuid(),players[0],players[1],now.AddMinutes(-3),true);
        var mixed=new[]{duo,tickets[2],tickets[3]};
        assert(policy.Select(mixed,map,samples,"fixture",now)?.Lineup.Kind==RankedLineupKind.DuoVs2Solo &&
            policy.Select([duo,tickets[2],tickets[3] with {EnqueuedAt=now.AddSeconds(-44)}],map,samples,"fixture",now) is null &&
            policy.Select([duo,tickets[2],tickets[3] with {MayMix=false}],map,samples,"fixture",now) is null,
            "mixed requires every ticket wait and consent");
        var skew=map.ToDictionary(x=>x.Key,x=>x.Value);
        skew[players[0]]=new(500,0.25);skew[players[1]]=new(500,0.25);
        assert(policy.Select(mixed,skew,samples,"fixture",now) is null,"oldest mixed ticket cannot bypass hard fairness");
        samples[players[3]]=sample with {AccountId=players[3],LossRatio=.2};
        assert(policy.Select(tickets,map,samples,"fixture",now) is null,"long wait cannot bypass connection limit");
        bool invalid=false;
        try{_=new RankedMatchPolicy("invalid",skill,net,bands,.61,null);}catch(ArgumentException){invalid=true;}
        assert(invalid,"absolute favored-side bound cannot exceed 60 percent");
        // The existing free room path has no balance parameter and opens for four humans.
        var room=new GameRoom(Guid.NewGuid(),"FREEFIX","free",players[0],30,ClassicRules.ImmutableId);
        foreach(var player in players.Skip(1)) room.Join(player);
        bool rankedPublic=false;
        try{_=new GameRoom(Guid.NewGuid(),"RANKFIX","ranked",players[0],30,ClassicRules.ImmutableId);}
        catch(GameRuleException){rankedPublic=true;}
        assert(rankedPublic,"free room access remains independent of wallet and public ranked room construction is closed");
        var admissionFields=typeof(RankedAdmissionSubject).GetProperties().Select(p=>p.Name).Order(StringComparer.Ordinal);
        assert(admissionFields.SequenceEqual(new[]{"AccountId","ActiveSession","Human","MixedConsent","Participation","ReputationEligible","Skill","Suspended"}),
            "commercial fields excluded from admission contract");
    }

    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci"||(parsed.Host!="127.0.0.1"&&parsed.Host!="localhost"))
        {Console.WriteLine("NOT EXECUTED: queue fixture requires disposable loopback hokmnameh_ci.");return;}
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var players=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        foreach(var account in players)
        {
            await using var add=new NpgsqlCommand("INSERT INTO accounts(id) VALUES(@account)",c);
            add.Parameters.AddWithValue("account",account);await add.ExecuteNonQueryAsync();
        }
        var store=new PostgresRankedQueueStore(cs);var partyId=Guid.NewGuid();var invite=Guid.NewGuid();
        var party=await store.CreatePartyAsync(partyId,players[0],now)??throw new InvalidOperationException("party create failed");
        var invited=await store.ApplyPartyAsync(partyId,new(RankedPartyOperation.Invite,players[0],party.PartyVersion,players[1],invite,TimeSpan.FromMinutes(1)),now);
        assert(invited is not null,"persisted invite");
        var wrong=await store.ApplyPartyAsync(partyId,new(RankedPartyOperation.Accept,players[2],invited!.PartyVersion,InviteId:invite),now);
        assert(wrong is null,"third person cannot accept");
        var accepted=await store.ApplyPartyAsync(partyId,new(RankedPartyOperation.Accept,players[1],invited.PartyVersion,InviteId:invite),now);
        assert(accepted?.PartnerId==players[1],"persisted bilateral acceptance");
        var ticket=Guid.NewGuid();var net=Network();
        RankedAdmissionSubject[] duo=[Subject(players[0]),Subject(players[1])];
        RankedNetworkSnapshot[] samples=[Sample(players[0],now),Sample(players[1],now)];
        Task<RankedQueueWrite> Enqueue(Guid id)=>store.EnqueueAsync(players[0],id,partyId,accepted!.PartyVersion,duo,samples,net,"fixture",now);
        var concurrent=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Enqueue(ticket)));
        assert(concurrent.Count(x=>x==RankedQueueWrite.Appended)==1&&concurrent.Count(x=>x==RankedQueueWrite.AlreadyRecorded)==3,
            "concurrent Duo exact enqueue produces one ticket and two claims");
        assert(await Enqueue(Guid.NewGuid())==RankedQueueWrite.Conflict,"second ticket for same humans rejected");
        assert(await store.EnqueueAsync(players[0],Guid.NewGuid(),null,null,duo,samples,net,"fixture",now)==RankedQueueWrite.AdmissionRejected,
            "Duo cannot silently become Solo");
        assert(await store.EnqueueAsync(players[2],Guid.NewGuid(),null,null,players.Select(Subject).ToArray(),
            players.Select(p=>Sample(p,now)).ToArray(),net,"fixture",now)==RankedQueueWrite.AdmissionRejected &&
            await store.EnqueueAsync(players[2],Guid.NewGuid(),null,null,players.Take(3).Select(Subject).ToArray(),
            players.Take(3).Select(p=>Sample(p,now)).ToArray(),net,"fixture",now)==RankedQueueWrite.AdmissionRejected,
            "full party and Trio do not enter ranked queue");
        assert(!await store.CancelQueuedAsync(players[2],ticket),"foreign cancellation rejected");
        await using(var read=new NpgsqlCommand("""
            SELECT count(*) FROM ranked_queue_members_v1 WHERE ticket_id=@ticket AND rtt_ms=40 AND jitter_ms=5 AND loss_ratio=.01
            """,c))
        {
            read.Parameters.AddWithValue("ticket",ticket);assert((long)(await read.ExecuteScalarAsync())! ==2,"network samples persisted for both members");
        }
        var departed=await store.ApplyPartyAsync(partyId,new(RankedPartyOperation.Leave,players[1],accepted!.PartyVersion),now.AddSeconds(1));
        assert(departed is { PartnerId:null }&&await Enqueue(ticket)==RankedQueueWrite.AdmissionRejected,
            "party version invalidates old Duo");
        await using(var read=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM ranked_queue_claims_v1 WHERE ticket_id=@ticket),
              (SELECT state FROM ranked_queue_tickets_v1 WHERE ticket_id=@ticket)
            """,c))
        {
            read.Parameters.AddWithValue("ticket",ticket);
            await using var r=await read.ExecuteReaderAsync();assert(await r.ReadAsync()&&r.GetInt64(0)==0&&r.GetString(1)=="cancelled",
                "membership change atomically cancels stale ticket and releases claims");
        }
        var soloTicket=Guid.NewGuid();
        assert(await store.EnqueueAsync(players[1],soloTicket,null,null,[Subject(players[1])],[samples[1]],net,"fixture",now)==RankedQueueWrite.Appended &&
            await store.CancelQueuedAsync(players[1],soloTicket),"former partner can explicitly enqueue and cancel Solo");
    }
}
