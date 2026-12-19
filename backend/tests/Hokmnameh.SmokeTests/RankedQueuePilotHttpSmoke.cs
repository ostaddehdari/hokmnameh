using System.Net.Http.Json;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Unity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RankedQueuePilotHttpSmoke
{
    private sealed class Clock(DateTimeOffset now):TimeProvider
    { internal DateTimeOffset Current=now;public override DateTimeOffset GetUtcNow()=>Current; }
    private sealed class Authority:IRankedQueuePilotAuthority
    {
        internal HashSet<Guid> Allowed=new();internal Guid PoorNetwork;
        public Task<RankedQueuePilotAdmission?> ResolveAsync(Guid actor,DateTimeOffset now,CancellationToken ct)=>
            Task.FromResult<RankedQueuePilotAdmission?>(Allowed.Contains(actor)?new(
                new(actor,true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true),
                new(actor,"fixture",now,5,actor==PoorNetwork?400:40,5,.01),
                new("fixture-dev",TimeSpan.FromMinutes(2),2,100,30,.05),"fixture"):null);
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        var clock=new Clock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var authority=new Authority();using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));var ct=timeout.Token;
        const string root="/hokmnameh/api/v1/ranked/pilot";
        WebApplication Build(string env,bool enabled,bool authorized)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:Ranked:DevelopmentQueueEnabled"]=enabled.ToString(),["Hokm:Ranked:DevelopmentInviteSeconds"]="120"});
            b.Services.AddSingleton<AuthService>();b.Services.AddSingleton<TimeProvider>(clock);
            if(authorized)b.Services.AddSingleton<IRankedQueuePilotAuthority>(authority);
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>
            {l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDevelopmentRankedQueue(app);return app;
        }
        foreach(var (env,flag,authorized) in new[]{("Development",false,true),("Development",true,false),("Production",true,true)})
        {
            await using var disabled=Build(env,flag,authorized);await disabled.StartAsync(ct);
            try{using var h=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};using var r=await h.GetAsync(root+"/own",ct);
                assert((int)r.StatusCode==404,"ranked pilot absent without trusted authority/flag or outside Development");
                using var status=await h.GetAsync(root+"/status",ct);assert((int)status.StatusCode==404,"own status absent outside trusted development pilot");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using var host=Build("Development",true,true);await host.StartAsync(ct);
        try
        {
            var auth=host.Services.GetRequiredService<AuthService>();
            var people=await Task.WhenAll(Enumerable.Range(0,6).Select(_=>auth.CreateGuestAsync(ct)));
            authority.Allowed.UnionWith(people.Take(5).Select(x=>x.AccountId));authority.PoorNetwork=people[4].AccountId;
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            async Task<(int Code,JsonElement? Data,bool NoStore)> Send(string path,HttpMethod method,GuestIdentity? actor,object? body=null)
            {
                using var req=new HttpRequestMessage(method,root+path);
                if(actor!=null)req.Headers.Authorization=new("Bearer",actor.AccessToken);
                if(body!=null)req.Content=JsonContent.Create(body);
                using var res=await http.SendAsync(req,ct);var text=await res.Content.ReadAsStringAsync(ct);
                JsonElement? data=null;if(text.Length>0&&res.Content.Headers.ContentType?.MediaType=="application/json")
                {using var json=JsonDocument.Parse(text);data=json.RootElement.Clone();}
                return ((int)res.StatusCode,data,res.Headers.CacheControl?.NoStore==true);
            }
            assert((await Send("/own",HttpMethod.Get,null)).Code==401,"ranked own state requires bearer");
            assert((await Send("/status",HttpMethod.Get,null)).Code==401,"ranked player status requires bearer");
            var fields=new JsonSerializerOptions{IncludeFields=true};
            async Task<RankedStatusSample> Snapshot(GuestIdentity actor)
            {
                var status=await Send("/status?accountId="+people[3].AccountId,HttpMethod.Get,actor);
                assert(status.Code==200&&status.NoStore&&status.Data!.Value.GetProperty("accountId").GetGuid()==actor.AccountId,
                    "ranked status is own-account and no-store regardless of query");
                var raw=status.Data!.Value.GetRawText();
                assert(!people.Where(p=>p.AccountId!=actor.AccountId).Any(p=>raw.Contains(p.AccountId.ToString("D"),StringComparison.OrdinalIgnoreCase))&&
                    !raw.Contains("skillMean",StringComparison.OrdinalIgnoreCase)&&!raw.Contains("wallet",StringComparison.OrdinalIgnoreCase),
                    "status omits other identities, hidden skill and wallet");
                return JsonSerializer.Deserialize<RankedStatusSample>(raw,fields)??throw new Exception("status fixture JSON");
            }
            var tracker=new RankedPlayerStatusTracker();
            var idle=await Snapshot(people[0]);int idleGeneration=tracker.Begin(people[0].AccountId,100);
            assert(tracker.Accept(idleGeneration,idle,100.1)&&tracker.Current(100.1)?.queue.state=="idle",
                "real wire JSON is accepted in headless Unity projection; absent cups not zero balance");
            var noProof=await Send("/solo",HttpMethod.Post,people[5],new{ticketId=Guid.NewGuid(),accountId=people[0].AccountId});
            var badNet=await Send("/solo",HttpMethod.Post,people[4],new{ticketId=Guid.NewGuid(),rttMs=1});
            assert(noProof.Code==422&&noProof.Data!.Value.GetProperty("code").GetString()=="admission_rejected"&&
                badNet.Code==422&&badNet.Data!.Value.GetProperty("code").GetString()=="network_rejected",
                "server proof governs admission and network; caller cannot spoof actor or RTT");
            var tickets=people.Take(4).Select(x=>new RankedQueueTicket(Guid.NewGuid(),x.AccountId,null,clock.Current,true)).ToArray();
            for(int i=0;i<4;i++)
                assert((await Send("/solo",HttpMethod.Post,people[i],new{ticketId=tickets[i].TicketId})).Code==200,"authenticated Solo queue pilot");
            var repeated=await Send("/solo",HttpMethod.Post,people[0],new{ticketId=tickets[0].TicketId});
            var other=await Send("/solo",HttpMethod.Post,people[0],new{ticketId=Guid.NewGuid()});
            assert(repeated.Code==200&&other.Code==409&&other.Data!.Value.GetProperty("code").GetString()=="active_or_conflicting_ticket",
                "same request replay and exclusive ticket reason");
            var own=await Send("/own",HttpMethod.Get,people[0]);
            assert(own.Code==200&&own.NoStore&&own.Data!.Value.GetProperty("ticketId").GetGuid()==tickets[0].TicketId&&
                !people.Skip(1).Any(x=>own.Data.Value.GetRawText().Contains(x.AccountId.ToString("D"),StringComparison.OrdinalIgnoreCase)),
                "own queue projection omits peer account and measurement data");
            var queued=await Snapshot(people[0]);int queuedGeneration=tracker.Begin(people[0].AccountId,101);
            assert(tracker.Accept(queuedGeneration,queued,101.1)&&tracker.Current(101.1)?.queue.partySize==1&&
                tracker.Queue(103).CanCancel&&tracker.Queue(103).WaitedSeconds is int&&tracker.LastRoundTripMilliseconds(103)>0&&
                tracker.Current(109.1)==null&&!tracker.Queue(109.1).CanCancel,"actual own queue projection, elapsed wait, latency and stale cancel lock");
            assert(!tracker.Accept(idleGeneration,idle,103),"superseded response cannot replace latest own snapshot");
            var wrongActor=await Snapshot(people[1]);int wrong=tracker.Begin(people[0].AccountId,104);
            assert(!tracker.Accept(wrong,wrongActor,104.1)&&tracker.Current(104.1)==null,"cross-account response rejected by client projection");
            var proposal=RankedCandidateSelection.Propose(tickets,clock.Current,null,_=>0m)!;
            Guid reservation=Guid.NewGuid(),candidate=Guid.NewGuid(),server=Guid.NewGuid();
            var journal=new PostgresRankedReadyStore(cs);
            var ready=await journal.ReserveAsync(proposal,candidate,reservation,server,"fixture-dev",clock.Current,TimeSpan.FromSeconds(20),ct)
                ??throw new InvalidOperationException("fixture reservation");
            clock.Current=clock.Current.AddSeconds(1);
            string readyPath="/ready/"+reservation.ToString("D");
            assert((await Send(readyPath,HttpMethod.Post,people[5],new{receiptId=Guid.NewGuid(),expectedRevision=0,decision="ready"})).Code==404,
                "nonmember cannot answer a known reservation");
            var offered=await Snapshot(people[0]);int readyGeneration=tracker.Begin(people[0].AccountId,105);
            assert(tracker.Accept(readyGeneration,offered,105.1)&&tracker.Ready(105.1).CanAnswer&&
                tracker.Ready(105.1).ReadyCount==0&&!tracker.Queue(105.1).CanCancel,"real Ready view uses committed deadline/count and disables cancellation");
            for(int i=0;i<4;i++)
            {
                var dto=await Send(readyPath,HttpMethod.Post,people[i],new{receiptId=Guid.NewGuid(),expectedRevision=i,decision="ready",accountId=people[5].AccountId});
                assert(dto.Code==200&&dto.Data!.Value.GetProperty("readyCount").GetInt32()==i+1,"four distinct authenticated Ready answers");
                if(i==0){var answered=await Snapshot(people[0]);var pendingAnswer=await Snapshot(people[1]);
                    assert(answered.queue.ready.ownAnswered&&!answered.queue.ready.canAnswer&&pendingAnswer.queue.ready.canAnswer&&pendingAnswer.queue.ready.readyCount==1,
                        "only own committed Ready answer changes own answer permission");}
                ready=await journal.ReadInternalAsync(reservation,ct)??throw new InvalidOperationException("journal");
                if(i<3)assert(ready.ToAllocatorCandidate(reservation,ready.Fence,ready.Revision,clock.Current)==null,
                    "three or fewer Ready answers cannot allocate");
            }
            var allReady=await Snapshot(people[0]);assert(allReady.queue.ready.readyCount==4&&!allReady.queue.ready.canAnswer,"all four Ready confirmed, no client start inference");
            var allocator=new RankedSessionAllocator(cs,[server],clock);
            var prepared=allocator.Allocate(ready,reservation,ready.Fence,ready.Revision);
            var state=await Send("/own",HttpMethod.Get,people[0]);
            assert(state.Data!.Value.GetProperty("state").GetString()=="prepared_no_start"&&
                !state.Data.Value.GetRawText().Contains(prepared.MatchId.ToString("D"),StringComparison.OrdinalIgnoreCase),
                "prepared allocation is not a started room; no unpublished MatchId");
            var preparedStatus=await Snapshot(people[0]);assert(preparedStatus.queue.state=="prepared_no_start","status distinguishes prepared from started");
            var pending=allocator.RequestQueueReturn(candidate,prepared.MatchId,RankedReturnReason.WorkerRejected);
            clock.Current=ready.Deadline;
            assert(await new RankedQueueReturnReconciler(allocator,journal,clock).ReconcileAsync(pending,ct) is {State:"returned"},"fixture return acknowledged");
            assert((await Send("/own",HttpMethod.Get,people[0])).Data!.Value.GetProperty("state").GetString()=="queued",
                "owner sees original queue after failed allocation");
            var returnedStatus=await Snapshot(people[0]);assert(returnedStatus.queue.state=="queued"&&returnedStatus.queue.ticketId==tickets[0].TicketId.ToString("D")&&returnedStatus.queue.canCancel,
                "safe return projects original elapsed queue, cancel remains available");
            assert((await Send("/tickets/"+tickets[0].TicketId,HttpMethod.Delete,people[5])).Code==404&&
                (await Send("/tickets/"+tickets[0].TicketId,HttpMethod.Delete,people[0])).Code==204,"owner-only cancellation");
            var queue=new PostgresRankedQueueStore(cs);
            foreach(var t in tickets.Skip(1))await queue.CancelQueuedAsync(t.FirstAccountId,t.TicketId,ct);
            Guid partyId=Guid.NewGuid(),inviteId=Guid.NewGuid(),duoTicket=Guid.NewGuid();string partyPath="/party/"+partyId;
            assert((await Send("/party",HttpMethod.Post,people[0],new{partyId})).Code==200&&
                (await Send(partyPath,HttpMethod.Get,people[2])).Code==404,"private Duo party scoped to members");
            assert((await Send(partyPath+"/change",HttpMethod.Post,people[0],new{expectedVersion=1,operation="invite",invitee=people[1].AccountId,inviteId})).Code==200,"invite sent");
            var inviter=await Snapshot(people[0]);var invitee=await Snapshot(people[1]);var foreign=await Snapshot(people[2]);
            assert(inviter.party.isLeader&&inviter.party.invitePending&&!inviter.party.canQueue&&invitee.invitations.Length==1&&
                invitee.invitations[0].inviteId==inviteId.ToString("D")&&foreign.invitations.Length==0,"redacted own party and addressed invitation projection");
            assert(
                (await Send(partyPath+"/change",HttpMethod.Post,people[2],new{expectedVersion=2,operation="accept",inviteId})).Code==404&&
                (await Send(partyPath+"/change",HttpMethod.Post,people[1],new{expectedVersion=2,operation="accept",inviteId})).Code==200,"only addressed authenticated player accepts private invitation");
            var acceptedLeader=await Snapshot(people[0]);var acceptedPartner=await Snapshot(people[1]);
            assert(acceptedLeader.party.hasPartner&&acceptedLeader.party.canQueue&&!acceptedPartner.party.isLeader&&!acceptedPartner.party.canQueue&&
                acceptedPartner.party.hasPartner,"both clients see bilateral acceptance; only leader queues intact Duo");
            assert((await Send(partyPath+"/change",HttpMethod.Post,people[0],new{expectedVersion=3,operation="invite",invitee=people[2].AccountId,inviteId=Guid.NewGuid()})).Code==409,
                "Duo cannot add third member");
            assert((await Send(partyPath+"/queue",HttpMethod.Post,people[1],new{expectedVersion=3,ticketId=duoTicket})).Code==404&&
                (await Send(partyPath+"/queue",HttpMethod.Post,people[0],new{expectedVersion=3,ticketId=duoTicket})).Code==200,
                "leader queues intact authenticated Duo using two trusted proofs");
            var duoOwn=await Send("/own",HttpMethod.Get,people[1]);
            assert(duoOwn.Data!.Value.GetProperty("ticketId").GetGuid()==duoTicket&&duoOwn.Data.Value.GetProperty("partySize").GetInt32()==2,
                "partner sees same intact queue ticket");
            assert((await Send(partyPath+"/change",HttpMethod.Post,people[1],new{expectedVersion=3,operation="leave"})).Code==200&&
                (await Send("/own",HttpMethod.Get,people[0])).Data!.Value.GetProperty("state").GetString()=="idle"&&
                (await Send("/own",HttpMethod.Get,people[1])).Data!.Value.GetProperty("state").GetString()=="idle",
                "party leave cancels shared queue ticket, never silently creates Solo");
            Console.WriteLine("PASS: S07-W02-T03 / S06-W05-T01/T02/T03 real own status wire, Solo/Duo/Ready, latency, stale response and secure queue return");
            Console.WriteLine("PASS: S07-W04-T02 private authenticated Duo party pilot");
            Console.WriteLine("PASS: S07-W04-T03 / S07-W06-T02 real loopback authenticated queue/Ready, visible reason, no peer data or ghost match");
        }
        finally{await host.StopAsync(CancellationToken.None);}
    }
}
