using Hokmnameh.Api;
using Hokmnameh.Core;
using Npgsql;

internal static class SponsoredSkinPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var config=new NpgsqlConnectionStringBuilder(cs);
        if(config.Database!="hokmnameh_ci"||config.Host is not("localhost" or "127.0.0.1"))return;
        await using var db=new NpgsqlConnection(cs);await db.OpenAsync();
        var ct=CancellationToken.None;var store=new SponsoredSkinStore(cs);
        var accounts=Enumerable.Range(0,5).Select(_=>Guid.NewGuid()).ToArray();
        foreach(var a in accounts)Exec(db,"INSERT INTO accounts(id) VALUES(@a)",("a",a));
        var campaign=Guid.NewGuid();var approved=new ApprovedSponsoredSkin(campaign,"fixture-brand");
        var roster=Enumerable.Range(0,4).Select(s=>new SponsoredRosterSeat(accounts[s],new(s,true,s==1,approved))).ToArray();
        Guid Seed(string mode="free")
        {
            var m=Guid.NewGuid();
            Exec(db,"INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at) VALUES(@m,@r,@mode,clock_timestamp()-interval '1 minute')",
                ("m",m),("r",ClassicRules.ImmutableId),("mode",mode));
            for(short s=0;s<4;s++)Exec(db,"INSERT INTO match_participants(match_id,seat,account_id) VALUES(@m,@s,@a)",("m",m),("s",s),("a",accounts[s]));
            return m;
        }
        void Event(Guid m,long seq,short seat,string kind)
        {
            Exec(db,"""
                INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind)
                VALUES(@m,@seq,@action,@seat,@r,clock_timestamp(),@seq,@kind)
                """,("m",m),("seq",seq),("action",Guid.NewGuid()),("seat",seat),("r",ClassicRules.ImmutableId),("kind",kind));
            Exec(db,"UPDATE recorded_matches SET audit_sequence=@seq WHERE id=@m",("seq",seq),("m",m));
        }
        DateTimeOffset Now()
        {
            using var q=new NpgsqlCommand("SELECT clock_timestamp()",db);
            return new DateTimeOffset((DateTime)q.ExecuteScalar()!);
        }
        var free=Seed();var late=Seed();var practice=Seed("practice");var full=Seed("ranked");
        Event(late,1,-1,"round-started");
        assert(await store.FreezeAsync(late,roster,ct)==SponsoredFreezeResult.Unavailable&&
            await store.FreezeAsync(practice,roster,ct)==SponsoredFreezeResult.Unavailable,"sponsor snapshot only before official free/ranked start");
        var wrong=roster.ToArray();wrong[0]=wrong[0] with {OriginalAccount=accounts[4]};
        assert(await store.FreezeAsync(free,wrong,ct)==SponsoredFreezeResult.Unavailable,"roster mismatch denied");
        var bot=roster.ToArray();bot[0]=new(null,new(0,false,false,approved));
        assert(await store.FreezeAsync(free,bot,ct)==SponsoredFreezeResult.Unavailable,"not-full original human roster cannot freeze");
        var race=await Task.WhenAll(store.FreezeAsync(free,roster,ct),store.FreezeAsync(free,roster.Reverse().ToArray(),ct));
        assert(race.Count(x=>x==SponsoredFreezeResult.Frozen)==1&&race.Count(x=>x==SponsoredFreezeResult.AlreadyFrozen)==1,"concurrent identical snapshot freeze");
        var changed=roster.ToArray();changed[1]=changed[1] with {Display=changed[1].Display with {HasPersonalSkin=false}};
        assert(await store.FreezeAsync(free,changed,ct)==SponsoredFreezeResult.Conflict&&
            await store.ReadForParticipantAsync(free,accounts[0],ct)==null,"immutable freeze and not visible before start");
        assert(await store.FreezeAsync(full,changed,ct)==SponsoredFreezeResult.Frozen,"four-seat maximum fixture");
        SponsoredRenderAttestation Proof(Guid m,int seat,Guid? id=null)=>new(id??Guid.NewGuid(),new(m,seat,campaign,approved.SkinId),Now());
        assert(await store.RecordVerifiedAsync(Proof(free,0),ct)==SponsoredExposureDecision.Conflict,"cannot record before official transition");
        Event(free,1,-1,"round-started");Event(full,1,-1,"round-started");
        var view=await store.ReadForParticipantAsync(free,accounts[2],ct);
        var fullView=await store.ReadForParticipantAsync(full,accounts[0],ct);
        assert(view is not null&&view.Slots.Select(x=>x.Seat).SequenceEqual(new[]{0,2,3})&&
            fullView is not null&&fullView.Slots.Count==4&&await store.ReadForParticipantAsync(free,accounts[4],ct)==null,
            "participant-only fixed ordered three slots with personal precedence, four maximum");
        // Serialize the real isolated DB projection exactly as the web endpoint uses it.
        var jsonOptions=new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web){IncludeFields=true};
        string rawSponsor=System.Text.Json.JsonSerializer.Serialize(view,jsonOptions);
        assert(Hokmnameh.Unity.RealtimeEnvelope.TrySponsorSkinJson(rawSponsor),"exact actual sponsor JSON projection before Unity deserialization");
        string RenderSlots(string slots)=>"{\"revision\":\"sponsor-skin-presentation-v1\",\"matchId\":\""+free.ToString("D")+"\",\"slots\":"+slots+"}";
        foreach(var bad in new[]{"[{\"skinId\":\"fixture\"}]","[{\"seat\":0,\"Seat\":1,\"skinId\":\"fixture\"}]",
            "[{\"seat\":0,\"seat\":1,\"skinId\":\"fixture\"}]","[{\"seat\":\"0\",\"skinId\":\"fixture\"}]",
            "[{\"seat\":0,\"skinId\":\"fixture\",\"imageUrl\":\"remote\"}]","null"})
            assert(!Hokmnameh.Unity.RealtimeEnvelope.TrySponsorSkinJson(RenderSlots(bad)),"missing/ambiguous/unknown sponsor fields rejected");
        assert(Hokmnameh.Unity.RealtimeEnvelope.TrySponsorSkinJson(RenderSlots("[]")),"empty eligible slots valid");
        Console.WriteLine("PASS: S10-W02-T02 actual isolated sponsor wire rejects missing default seat, duplicate fields and remote metadata");
        var readFence=new Hokmnameh.Unity.RoomProjectionFence();
        long abandoned=readFence.Generation;
        assert(readFence.Accept(abandoned,true),"current sponsor abort may release its own pending state");
        readFence.Invalidate();
        long replacement=readFence.Generation;
        assert(!readFence.Accept(abandoned,true)&&readFence.Accept(replacement,true),
            "old sponsor coroutine cannot release replacement pending read");
        Console.WriteLine("PASS: S10-W02-T02 sponsor read abort generation separation");
        var wire=System.Text.Json.JsonSerializer.Deserialize<Hokmnameh.Unity.SponsorView>(rawSponsor,jsonOptions);
        assert(wire is not null&&wire.ValidFor(free)&&!wire.ValidFor(full)&&wire.slots.Select(x=>x.seat).SequenceEqual(new[]{0,2,3})&&
            wire.slots.All(x=>x.skinId==approved.SkinId),"S10-W02-T02 actual isolated server projection maps to Unity wire with personal-skin precedence");
        var duplicate=System.Text.Json.JsonSerializer.Deserialize<Hokmnameh.Unity.SponsorView>(
            System.Text.Json.JsonSerializer.Serialize(new{revision=Hokmnameh.Unity.SponsorView.Revision,matchId=free,
                slots=new[]{new{seat=0,skinId="fixture-brand"},new{seat=0,skinId="fixture-brand"}}},jsonOptions),jsonOptions);
        var url=System.Text.Json.JsonSerializer.Deserialize<Hokmnameh.Unity.SponsorView>(
            System.Text.Json.JsonSerializer.Serialize(new{revision=Hokmnameh.Unity.SponsorView.Revision,matchId=free,
                slots=new[]{new{seat=0,skinId="https://fixture.invalid"}}},jsonOptions),jsonOptions);
        assert(duplicate is not null&&!duplicate.ValidFor(free)&&url is not null&&!url.ValidFor(free),"S10-W02-T02 duplicate seats and remote creative identifiers fail closed");
        var proof=Proof(free,0);
        var receiptRace=await Task.WhenAll(store.RecordVerifiedAsync(proof,ct),store.RecordVerifiedAsync(proof,ct));
        assert(receiptRace.Count(x=>x==SponsoredExposureDecision.Record)==1&&receiptRace.Count(x=>x==SponsoredExposureDecision.AlreadyRecorded)==1,
            "concurrent same evidence records exactly one receipt");
        assert(await store.RecordVerifiedAsync(Proof(full,0,proof.EvidenceId),ct)==SponsoredExposureDecision.Conflict&&
            await store.RecordVerifiedAsync(Proof(free,1),ct)==SponsoredExposureDecision.Conflict&&
            await store.RecordVerifiedAsync(Proof(free,2) with {Exposure=new(free,2,campaign,"wrong")},ct)==SponsoredExposureDecision.Conflict,
            "cross-match evidence reuse, personal seat and wrong approved skin rejected");
        Event(free,2,2,"seat-abandoned");
        assert(await store.RecordVerifiedAsync(Proof(free,2),ct)==SponsoredExposureDecision.Conflict,"abandoned seat cannot count");
        Event(free,3,2,"seat-reclaimed");
        assert(await store.RecordVerifiedAsync(Proof(free,2),ct)==SponsoredExposureDecision.Record,"reclaimed seat can count");
        assert(await store.RecordVerifiedAsync(Proof(free,3),ct)==SponsoredExposureDecision.Record,"third eligible seat");
        foreach(var seat in Enumerable.Range(0,4))
            assert(await store.RecordVerifiedAsync(Proof(full,seat),ct)==SponsoredExposureDecision.Record,"full fixture independent receipt");
        var total=(await store.CountAsync(campaign,Now().AddMinutes(-5),Now().AddMinutes(5),ct)).Single();
        assert(total.SkinId==approved.SkinId&&total.VerifiedExposures==7,"aggregate counts only: 3+4 slots with no duplicate, no billing");
        Exec(db,"UPDATE recorded_matches SET ended_at=clock_timestamp() WHERE id=@m",("m",free));
        assert(await store.ReadForParticipantAsync(free,accounts[0],ct)==null&&
            await store.RecordVerifiedAsync(Proof(free,3),ct)==SponsoredExposureDecision.Conflict,"ended match view and new observation unavailable");
        Console.WriteLine("PASS: sponsored skin PostgreSQL snapshot, original roster, personal precedence and exactly-once verified receipt");
    }
    private static void Exec(NpgsqlConnection db,string sql,params (string Key,object Value)[] args)
    {using var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in args)cmd.Parameters.AddWithValue(key,value);cmd.ExecuteNonQuery();}
}
