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
                assert((int)r.StatusCode==404,"ranked pilot absent without trusted authority/flag or outside Development");}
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
            var proposal=RankedCandidateSelection.Propose(tickets,clock.Current,null,_=>0m)!;
            Guid reservation=Guid.NewGuid(),candidate=Guid.NewGuid(),server=Guid.NewGuid();
            var journal=new PostgresRankedReadyStore(cs);
            var ready=await journal.ReserveAsync(proposal,candidate,reservation,server,"fixture-dev",clock.Current,TimeSpan.FromSeconds(20),ct)
                ??throw new InvalidOperationException("fixture reservation");
            clock.Current=clock.Current.AddSeconds(1);
            string readyPath="/ready/"+reservation.ToString("D");
            assert((await Send(readyPath,HttpMethod.Post,people[5],new{receiptId=Guid.NewGuid(),expectedRevision=0,decision="ready"})).Code==404,
                "nonmember cannot answer a known reservation");
            for(int i=0;i<4;i++)
            {
                var dto=await Send(readyPath,HttpMethod.Post,people[i],new{receiptId=Guid.NewGuid(),expectedRevision=i,decision="ready",accountId=people[5].AccountId});
                assert(dto.Code==200&&dto.Data!.Value.GetProperty("readyCount").GetInt32()==i+1,"four distinct authenticated Ready answers");
                ready=await journal.ReadInternalAsync(reservation,ct)??throw new InvalidOperationException("journal");
                if(i<3)assert(ready.ToAllocatorCandidate(reservation,ready.Fence,ready.Revision,clock.Current)==null,
                    "three or fewer Ready answers cannot allocate");
            }
            var allocator=new RankedSessionAllocator(cs,[server],clock);
            var prepared=allocator.Allocate(ready,reservation,ready.Fence,ready.Revision);
            var state=await Send("/own",HttpMethod.Get,people[0]);
            assert(state.Data!.Value.GetProperty("state").GetString()=="prepared_no_start"&&
                !state.Data.Value.GetRawText().Contains(prepared.MatchId.ToString("D"),StringComparison.OrdinalIgnoreCase),
                "prepared allocation is not a started room; no unpublished MatchId");
            var pending=allocator.RequestQueueReturn(candidate,prepared.MatchId,RankedReturnReason.WorkerRejected);
            clock.Current=ready.Deadline;
            assert(await new RankedQueueReturnReconciler(allocator,journal,clock).ReconcileAsync(pending,ct) is {State:"returned"},"fixture return acknowledged");
            assert((await Send("/own",HttpMethod.Get,people[0])).Data!.Value.GetProperty("state").GetString()=="queued",
                "owner sees original queue after failed allocation");
            assert((await Send("/tickets/"+tickets[0].TicketId,HttpMethod.Delete,people[5])).Code==404&&
                (await Send("/tickets/"+tickets[0].TicketId,HttpMethod.Delete,people[0])).Code==204,"owner-only cancellation");
            var queue=new PostgresRankedQueueStore(cs);
            foreach(var t in tickets.Skip(1))await queue.CancelQueuedAsync(t.FirstAccountId,t.TicketId,ct);
            Guid partyId=Guid.NewGuid(),inviteId=Guid.NewGuid(),duoTicket=Guid.NewGuid();string partyPath="/party/"+partyId;
            assert((await Send("/party",HttpMethod.Post,people[0],new{partyId})).Code==200&&
                (await Send(partyPath,HttpMethod.Get,people[2])).Code==404,"private Duo party scoped to members");
            assert((await Send(partyPath+"/change",HttpMethod.Post,people[0],new{expectedVersion=1,operation="invite",invitee=people[1].AccountId,inviteId})).Code==200&&
                (await Send(partyPath+"/change",HttpMethod.Post,people[2],new{expectedVersion=2,operation="accept",inviteId})).Code==404&&
                (await Send(partyPath+"/change",HttpMethod.Post,people[1],new{expectedVersion=2,operation="accept",inviteId})).Code==200,"only addressed authenticated player accepts private invitation");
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
            Console.WriteLine("PASS: S07-W04-T02 private authenticated Duo party pilot");
            Console.WriteLine("PASS: S07-W04-T03 / S07-W06-T02 real loopback authenticated queue/Ready, visible reason, no peer data or ghost match");
        }
        finally{await host.StopAsync(CancellationToken.None);}
    }
}
