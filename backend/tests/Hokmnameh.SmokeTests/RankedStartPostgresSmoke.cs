using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RankedStartPostgresSmoke
{
    private sealed class Clock(DateTimeOffset now):TimeProvider
    {internal DateTimeOffset Current=now;public override DateTimeOffset GetUtcNow()=>Current;}
    private sealed class Authority:IRankedStartAuthority
    {
        internal Guid Actor;
        internal RankedStartPermit? Permit;
        public Task<RankedStartPermit?> ResolveAsync(Guid actor,Guid candidateId,Guid reservationId,CancellationToken ct)=>
            Task.FromResult(actor==Actor&&Permit is { } p&&p.CandidateId==candidateId&&p.ReservationId==reservationId?p:null);
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());var clock=new Clock(now);
        var auth=new AuthService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs}).Build());
        var people=await Task.WhenAll(Enumerable.Range(0,6).Select(_=>auth.CreateGuestAsync(CancellationToken.None)));
        var users=people.Take(4).Select(p=>p.AccountId).ToArray();var authority=new Authority{Actor=people[4].AccountId};
        var key=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); // disposable synthetic audit key; never logged
        var store=PostgresMatchStore.ForRankedWorker(cs,key);var starter=new RankedSessionStarter(cs,store,authority,clock);
        var queue=new PostgresRankedQueueStore(cs);
        var tickets=users.Select(a=>new RankedQueueTicket(Guid.NewGuid(),a,null,now,true)).ToArray();
        for(int i=0;i<4;i++)assert(await queue.EnqueueAsync(users[i],tickets[i].TicketId,null,null,
            [new(users[i],true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true)],
            [new(users[i],"fixture",now,5,40,5,.01)],new("fixture-ranked-start",TimeSpan.FromMinutes(2),2,100,30,.05),"fixture",now)==RankedQueueWrite.Appended,
            "four authenticated fixture subjects enter rank queue");
        var proposal=RankedCandidateSelection.Propose(tickets,now,null,_=>0m)!;
        var cId=Guid.NewGuid();var rId=Guid.NewGuid();var server=Guid.NewGuid();var readyStore=new PostgresRankedReadyStore(cs);
        var strategy=await readyStore.ReserveAsync(proposal,cId,rId,server,"fixture-ready-policy",now,TimeSpan.FromSeconds(30))
            ??throw new Exception("fixture reservation missing");
        var permit=new RankedStartPermit(cId,rId,server,Guid.NewGuid(),"fixture-ready-policy",30);authority.Permit=permit;
        var allocator=new RankedSessionAllocator(cs,[server],clock);
        for(int i=0;i<3;i++)
            strategy=await readyStore.RespondAsync(rId,strategy.Fence,strategy.Revision,users[i],tickets[i].TicketId,Guid.NewGuid(),RankedReadyDecision.Ready,now)
                ??throw new Exception("fixture Ready response missing");
        assert(await starter.StartAsync(authority.Actor,cId,rId)==null&&await starter.ReadOwnAsync(users[0])==null,
            "three positive answers cannot expose MATCH_STARTED");
        try{allocator.Allocate(strategy,rId,strategy.Fence,strategy.Revision);assert(false,"three Ready never allocate");}
        catch(GameRuleException){assert(true,"three Ready never allocate");}
        strategy=await readyStore.RespondAsync(rId,strategy.Fence,strategy.Revision,users[3],tickets[3].TicketId,Guid.NewGuid(),RankedReadyDecision.Ready,now)
            ??throw new Exception("fourth Ready missing");
        var allocation=allocator.Allocate(strategy,rId,strategy.Fence,strategy.Revision);
        assert(allocation.State=="prepared"&&await starter.ReadOwnAsync(users[0])==null,"prepared allocation is not public match start");
        authority.Permit=permit with{ReadyWindowSeconds=31};
        assert(await starter.StartAsync(authority.Actor,cId,rId)==null,"unapproved Ready duration cannot start");
        authority.Permit=permit;
        assert(await starter.StartAsync(users[0],cId,rId)==null,"player cannot initiate worker start");
        var races=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>starter.StartAsync(authority.Actor,cId,rId)));
        var started=races[0]??throw new Exception("ranked fixture start failed");
        assert(races.All(x=>x==started)&&started.MatchId==allocation.MatchId&&started.Event=="MATCH_STARTED",
            "concurrent worker starts yield one immutable match receipt");
        await using var db=new NpgsqlConnection(cs);await db.OpenAsync();
        async Task<long> Count(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);cmd.Parameters.AddWithValue("m",started.MatchId);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        assert(await Count("SELECT count(*) FROM recorded_matches WHERE id=@m AND game_mode='ranked' AND audit_sequence=0")==1&&
            await Count("SELECT count(*) FROM ranked_match_starts_v1 WHERE match_id=@m")==1&&
            await Count("SELECT count(*) FROM match_participants WHERE match_id=@m")==4&&
            await Count("SELECT count(*) FROM royal_match_focus_v1 WHERE match_id=@m")==4&&
            await Count("SELECT count(*) FROM match_room_checkpoints_v1 WHERE match_id=@m AND pending_round=1 AND requires_cut AND game_mode='ranked'")==1,
            "atomic match, four humans, frozen Focus, encrypted Cut checkpoint and one start receipt");
        try{allocator.RequestQueueReturn(cId,allocation.MatchId,RankedReturnReason.WorkerRejected);assert(false,"started match cannot return queue");}
        catch(GameRuleException){assert(true,"started match cannot return queue");}
        try{_ = new PostgresMatchStore(cs,key,"ranked");assert(false,"public store cannot create ranked");}
        catch(ArgumentException){assert(true,"public store cannot create ranked");}
        try{_ = new GameRoom(Guid.NewGuid(),"AABBCCDD","ranked",users[0],30,ClassicRules.ImmutableId);assert(false,"public room cannot create ranked");}
        catch(GameRuleException){assert(true,"public room cannot create ranked");}
        var seatOwners=allocation.Seats.OrderBy(x=>x.Seat).Select(x=>people.Single(p=>p.AccountId==x.AccountId)).ToArray();
        assert(await starter.ReadOwnAsync(people[5].AccountId,started.MatchId)==null&&
            await starter.ReadOwnAsync(seatOwners[0].AccountId)==started,"own start is authenticated-seat scoped");
        var before=store.LoadRecovery(started.MatchId)??throw new Exception("sealed Cut not recoverable");
        using(before.Bundle)using(before.Pending)
            assert(before.Pending?.CommitmentHex==started.FirstCommitment&&before.Checkpoint.Seats.All(x=>x.HasValue),
                "restart restores same sealed first-round commitment");
        var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs,
            ["Hokm:AuditKeyBase64"]=key,["Hokm:Ranked:DevelopmentStartEnabled"]="true"});
        b.Services.AddSingleton<AuthService>();b.Services.AddSingleton<TimeProvider>(clock);b.Services.AddSingleton<IRankedStartAuthority>(authority);
        b.Services.ConfigureHttpJsonOptions(o=>o.SerializerOptions.IncludeFields=true);
        b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
        var action=Guid.NewGuid();var cut=new{cutIndex=17,actionId=action,stateVersion=0L};
        await using(var host=b.Build())
        {
            host.UseRouting();host.UseRateLimiter();assert(host.MapGroup("/hokmnameh").MapDevelopmentRankedStart(host),"explicit Development start pilot");
            await host.StartAsync();
            try
            {
                using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};const string root="/hokmnameh/api/v1/ranked/session/pilot";
                string room=root+"/"+started.MatchId;
                async Task<(int Code,JsonElement Data)> Send(GuestIdentity player,HttpMethod method,string path,object? data=null)
                {
                    using var req=new HttpRequestMessage(method,path);req.Headers.Authorization=new("Bearer",player.AccessToken);
                    if(data!=null)req.Content=JsonContent.Create(data);
                    using var res=await http.SendAsync(req);var body=await res.Content.ReadAsStringAsync();
                    JsonElement json=default;
                    if(!string.IsNullOrEmpty(body)&&res.Content.Headers.ContentType?.MediaType=="application/json")
                    {using var doc=JsonDocument.Parse(body);json=doc.RootElement.Clone();}
                    return((int)res.StatusCode,json);
                }
                assert((await Send(people[4],HttpMethod.Post,root+"/staff/start",new{candidateId=cId,reservationId=rId})).Code==200&&
                    (await Send(seatOwners[0],HttpMethod.Post,root+"/staff/start",new{candidateId=cId,reservationId=rId})).Code==409,
                    "staff-only exact start replay through loopback API");
                using var denied=await http.GetAsync(root+"/own");assert((int)denied.StatusCode==401,"ranked own start requires bearer");
                assert((await Send(people[5],HttpMethod.Get,room+"/state")).Code==404,"outsider cannot view ranked state");
                var own=await Send(seatOwners[3],HttpMethod.Get,root+"/own");
                assert(own.Code==200&&own.Data.GetProperty("firstCommitment").GetString()==started.FirstCommitment,"seat receives immutable E04 commitment before cut");
                var state=await Send(seatOwners[3],HttpMethod.Get,room+"/state");
                assert(state.Code==200&&state.Data.GetProperty("room").GetProperty("mode").GetString()=="ranked"&&
                    state.Data.GetProperty("room").GetProperty("playerCount").GetInt32()==4&&
                    state.Data.GetProperty("seatControls").EnumerateArray().All(x=>x.GetString()=="human")&&
                    state.Data.GetProperty("isYourCut").GetBoolean()&&state.Data.GetProperty("game").ValueKind==JsonValueKind.Null,
                    "four humans and no pre-start/practice bots or leaked hand");
                assert((await Send(seatOwners[0],HttpMethod.Post,room+"/cut",cut)).Code==403,"wrong cutter rejected");
                var initial=await Send(seatOwners[3],HttpMethod.Post,room+"/cut",cut);
                assert(initial.Code==200&&initial.Data.GetProperty("stateVersion").GetInt64()==3&&
                    initial.Data.GetProperty("game").GetProperty("hand").GetArrayLength()==5&&
                    initial.Data.GetProperty("game").GetProperty("shuffleCommitment").GetString()==started.FirstCommitment,
                    "E04 selected cut and initial five cards with committed seed");
                var trump=await Send(seatOwners[0],HttpMethod.Post,room+"/trump",new{suit=1,actionId=Guid.NewGuid(),stateVersion=3});
                assert(trump.Code==200&&trump.Data.GetProperty("stateVersion").GetInt64()==6&&
                    trump.Data.GetProperty("game").GetProperty("hand").GetArrayLength()==13,"E04 5+4+4 staged dealing");
                var leave=await Send(seatOwners[2],HttpMethod.Post,room+"/leave",new{controlEpoch=0,actionId=Guid.NewGuid()});
                assert(leave.Code==200&&leave.Data.GetProperty("yourControl").GetString()=="replacement-bot",
                    "only committed E02 departure creates replacement control after start");
                var reclaim=await Send(seatOwners[2],HttpMethod.Post,room+"/reclaim",new{controlEpoch=1,actionId=Guid.NewGuid()});
                assert(reclaim.Code==200&&reclaim.Data.GetProperty("yourControl").GetString()=="human","E02 reclaim restores original human seat");
            }
            finally{await host.StopAsync();}
        }
        var recovered=store.LoadRecovery(started.MatchId)??throw new Exception("post-deal ranked restore missing");
        using(recovered.Bundle)
        {
            var game=GameRoom.RestoreConsistent(recovered.Checkpoint,recovered.Bundle,store,30,recovered.Pending,clock);
            assert(game.Cut(seatOwners[3].AccountId,new(17,action,0)).Replayed&&
                recovered.Bundle.Events.Count==8&&recovered.Bundle.Rounds.Single().Commitment==started.FirstCommitment,
                "restart replays exact E04 cut, deal and control history without another event");
            game.DisconnectActorSockets();
        }
        clock.Current=now.AddSeconds(31);
        assert(await starter.StartAsync(authority.Actor,cId,rId)==started&&
            await readyStore.ExpireAsync(rId,strategy.Fence,strategy.Revision,clock.Current)==null,
            "post-deadline exact start replay and no expired queue return");
        Console.WriteLine("PASS: S04-W05-T02/T03 S07-W06-T02 committed four-Ready ranked start, durable E04 cut/deal and private E02 commands");
    }
}
