using System.Net.Http.Json;
using System.Text.Json;
using Hokmnameh.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RankedPolicyPilotPostgresSmoke
{
    private sealed class Clock(DateTimeOffset at):TimeProvider{public override DateTimeOffset GetUtcNow()=>at;}
    private sealed class Authority:IRankedRehearsalAuthority
    {
        internal Guid Author,Reviewer,Placer,Server=Guid.NewGuid();
        public Task<bool> IsAllowedAsync(Guid actor,RankedRehearsalRole role,CancellationToken ct)=>Task.FromResult(role switch
        {
            RankedRehearsalRole.Author=>actor==Author,RankedRehearsalRole.DryRun=>actor==Reviewer,
            RankedRehearsalRole.Reviewer=>actor==Reviewer||actor==Author,RankedRehearsalRole.Placement=>actor==Placer,
            _=>actor==Author||actor==Reviewer||actor==Placer
        });
        public Task<RankedRehearsalPlacement?> ResolvePlacementAsync(Guid actor,string region,CancellationToken ct)=>
            Task.FromResult<RankedRehearsalPlacement?>(actor==Placer&&region.StartsWith("fixture-policy-",StringComparison.Ordinal)?
                new(Server,"fixture-scale",TimeSpan.FromSeconds(25)):null);
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(55));var ct=timeout.Token;
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());var authority=new Authority();
        const string root="/hokmnameh/api/v1/ranked/policy/pilot",region="fixture-policy-solo",mixedRegion="fixture-policy-mixed",netVersion="fixture-policy-pilot-net";
        WebApplication Build(string env,bool enabled,bool trusted)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs,["Hokm:Ranked:DevelopmentPolicyEnabled"]=enabled.ToString()});
            b.Services.AddSingleton<AuthService>();b.Services.AddSingleton<TimeProvider>(new Clock(now));
            if(trusted)b.Services.AddSingleton<IRankedRehearsalAuthority>(authority);
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDevelopmentRankedPolicy(app);return app;
        }
        foreach(var (env,flag,trusted) in new[]{("Production",true,true),("Development",false,true),("Development",true,false)})
        {
            await using var disabled=Build(env,flag,trusted);await disabled.StartAsync(ct);
            try{using var h=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};using var r=await h.GetAsync(root+"/pointer",ct);
                assert((int)r.StatusCode==404,"policy pilot requires explicit Development flag and authority");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using var host=Build("Development",true,true);await host.StartAsync(ct);
        try
        {
            var auth=host.Services.GetRequiredService<AuthService>();
            var people=await Task.WhenAll(Enumerable.Range(0,12).Select(_=>auth.CreateGuestAsync(ct)));
            var author=people[0];var reviewer=people[1];var placer=people[2];var outsider=people[3];
            authority.Author=author.AccountId;authority.Reviewer=reviewer.AccountId;authority.Placer=placer.AccountId;
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            async Task<(int Code,string Body)> Send(string path,HttpMethod method,GuestIdentity actor,object? data=null)
            {
                using var req=new HttpRequestMessage(method,root+path);req.Headers.Authorization=new("Bearer",actor.AccessToken);
                if(data!=null)req.Content=JsonContent.Create(data);using var res=await http.SendAsync(req,ct);
                return ((int)res.StatusCode,await res.Content.ReadAsStringAsync(ct));
            }
            RankedPolicyDraft Draft(string version)=>new(version,"fixture-model","fixture-scale",100,1,30,netVersion,120,3,80,20,.03,
                [new(TimeSpan.Zero,.55),new(TimeSpan.FromSeconds(20),.56),new(TimeSpan.FromSeconds(45),.58),new(TimeSpan.FromSeconds(90),.60)],.60,true,45);
            var first=Draft("fixture-policy-pilot-a");var second=Draft("fixture-policy-pilot-b") with{MixedEnabled=false,MixedAfterSeconds=null};
            var invalid=Draft("fixture-policy-pilot-incomplete") with{MaximumRttMs=null};
            var reg=new PostgresRankedPolicyRegistry(cs);var previous=(await reg.ReadPointerAsync(ct))?.Revision??0;
            assert((await Send("/versions",HttpMethod.Post,outsider,first)).Code==403&&
                (await Send("/versions",HttpMethod.Post,author,first)).Code==200&&
                (await Send("/versions",HttpMethod.Post,author,second)).Code==200&&
                (await Send("/versions",HttpMethod.Post,author,invalid)).Code==200,"only trusted author may register immutable draft versions");
            object Move(string version,long rev,bool rollback=false)=>new{version,expectedRevision=rev,receiptId=Guid.NewGuid(),rollback};
            assert((await Send("/pointer",HttpMethod.Post,reviewer,Move(first.Version,previous))).Code==409,
                "version without dry run cannot publish");
            assert((await Send("/versions/"+invalid.Version+"/dry-run",HttpMethod.Post,reviewer,new{receiptId=Guid.NewGuid(),executedCases=999})).Code==422,
                "incomplete draft cannot manufacture a dry-run receipt");
            var receipt=new{receiptId=Guid.NewGuid(),executedCases=999};var run=await Send("/versions/"+first.Version+"/dry-run",HttpMethod.Post,reviewer,receipt);
            using(var result=JsonDocument.Parse(run.Body))assert(run.Code==200&&result.RootElement.GetProperty("result").GetProperty("executed").GetInt32()<100&&
                result.RootElement.GetProperty("result").GetProperty("executed").GetInt32()==result.RootElement.GetProperty("result").GetProperty("passed").GetInt32(),
                "server really executes deterministic dry-run cases, never client pass count");
            assert((await Send("/versions/"+first.Version+"/dry-run",HttpMethod.Post,reviewer,receipt)).Code==200&&
                (await Send("/versions/"+second.Version+"/dry-run",HttpMethod.Post,reviewer,new{receiptId=Guid.NewGuid()})).Code==200,
                "durable exact dry-run replay and independent second version");
            assert((await Send("/pointer",HttpMethod.Post,author,Move(first.Version,previous))).Code==409&&
                (await Send("/pointer",HttpMethod.Post,reviewer,Move(first.Version,previous))).Code==200,
                "author cannot approve own version; independent reviewer CAS succeeds");
            long revA=previous+1;
            var queue=new PostgresRankedQueueStore(cs);var net=new RankedNetworkPolicy(netVersion,TimeSpan.FromSeconds(120),3,80,20,.03);
            RankedAdmissionSubject Subject(Guid p)=>new(p,true,true,true,false,new RankedSkill(100,.01),RankedParticipation.None,true);
            RankedNetworkSnapshot Sample(Guid p,string r,DateTimeOffset at)=>new(p,r,at,5,40,5,.01);
            foreach(var x in people.Skip(4).Take(4))
                assert(await queue.EnqueueAsync(x.AccountId,Guid.NewGuid(),null,null,[Subject(x.AccountId)],[Sample(x.AccountId,region,now)],net,region,now,ct)==RankedQueueWrite.Appended,
                    "actual durable queue row for rehearsal selector");
            Guid reservation=Guid.NewGuid(),candidate=Guid.NewGuid();
            var place=new{reservationId=reservation,candidateId=candidate,expectedRevision=revA,region};
            assert((await Send("/reserve",HttpMethod.Post,outsider,place)).Code==403&&
                (await Send("/reserve",HttpMethod.Post,placer,place)).Code==200&&
                (await Send("/reserve",HttpMethod.Post,placer,place)).Code==200,"authorized durable queue selection and exact Ready reservation replay");
            assert((await Send("/reserve",HttpMethod.Post,placer,new{reservationId=reservation,candidateId=Guid.NewGuid(),expectedRevision=revA,region})).Code==409,
                "changed candidate cannot reuse reservation binding");
            var actual=await new PostgresRankedReadyStore(cs).ReadInternalAsync(reservation,ct);
            assert(actual is {Status:RankedReadyStatus.Pending,ReadyCount:0},"rehearsal reservation is not a started match");
            var duo=people.Skip(8).Take(4).Select(x=>x.AccountId).ToArray();
            var age=now.AddSeconds(-50);Guid partyId=Guid.NewGuid(),inv=Guid.NewGuid();
            var party=await queue.CreatePartyAsync(partyId,duo[0],age,ct)??throw new InvalidOperationException("duo");
            party=await queue.ApplyPartyAsync(partyId,new(RankedPartyOperation.Invite,duo[0],party.PartyVersion,duo[1],inv,TimeSpan.FromMinutes(1)),age,ct)??throw new InvalidOperationException("invite");
            party=await queue.ApplyPartyAsync(partyId,new(RankedPartyOperation.Accept,duo[1],party.PartyVersion,InviteId:inv),age,ct)??throw new InvalidOperationException("accept");
            assert(await queue.EnqueueAsync(duo[0],Guid.NewGuid(),partyId,party.PartyVersion,[Subject(duo[0]),Subject(duo[1])],
                [Sample(duo[0],mixedRegion,age),Sample(duo[1],mixedRegion,age)],net,mixedRegion,age,ct)==RankedQueueWrite.Appended,"durable intact Duo input");
            foreach(var id in duo.Skip(2))assert(await queue.EnqueueAsync(id,Guid.NewGuid(),null,null,[Subject(id)],[Sample(id,mixedRegion,age)],net,mixedRegion,age,ct)==RankedQueueWrite.Appended,
                "durable Solo in mixed regional bucket");
            assert((await Send("/pointer",HttpMethod.Post,reviewer,Move(second.Version,revA))).Code==200,"second policy revision activated only for rehearsal");
            long revB=revA+1;Guid mixedReservation=Guid.NewGuid(),mixedCandidate=Guid.NewGuid();
            var disabled=await Send("/reserve",HttpMethod.Post,placer,new{reservationId=mixedReservation,candidateId=mixedCandidate,expectedRevision=revB,region=mixedRegion});
            assert(disabled.Code==200&&disabled.Body.Contains("no_candidate"),"published Mixed disabled blocks actual persisted bucket");
            assert((await Send("/pointer",HttpMethod.Post,reviewer,Move(first.Version,revB,true))).Code==200,"authorized rollback to earlier version");
            var restored=await Send("/reserve",HttpMethod.Post,placer,new{reservationId=mixedReservation,candidateId=mixedCandidate,expectedRevision=revB+1,region=mixedRegion});
            assert(restored.Code==200&&restored.Body.Contains("reserved_no_start"),"rollback restores approved Mixed wait policy for persisted intact roster");
            await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
            await using var check=new NpgsqlCommand("""
                SELECT b.pointer_revision,b.policy_version,r.lineup_kind FROM ranked_policy_rehearsal_reservations_v1 b
                JOIN ranked_ready_reservations_v1 r USING(reservation_id) WHERE b.reservation_id IN(@solo,@mixed) ORDER BY b.pointer_revision
                """,c);
            check.Parameters.AddWithValue("solo",reservation);check.Parameters.AddWithValue("mixed",mixedReservation);
            await using var row=await check.ExecuteReaderAsync(ct);
            assert(await row.ReadAsync(ct)&&row.GetInt64(0)==revA&&row.GetString(1)==first.Version&&row.GetInt16(2)==(short)RankedLineupKind.Solo4&&
                await row.ReadAsync(ct)&&row.GetInt64(0)==revB+1&&row.GetString(1)==first.Version&&row.GetInt16(2)==(short)RankedLineupKind.DuoVs2Solo,
                "reservation preserves exact immutable pointer transition across publication and rollback");
            Console.WriteLine("PASS: S07-W07-T01 / S07-W05-T04/T05 actual authenticated rehearsal policy, dry run, CAS, durable Solo/Mixed selection and immutable rollback binding");
        }
        finally{await host.StopAsync(CancellationToken.None);}
    }
}
