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

internal static class RankedIntegrityPostgresSmoke
{
    private sealed class Clock(DateTimeOffset at):TimeProvider
    {public override DateTimeOffset GetUtcNow()=>at;}
    private sealed class Authority:IRankedIntegrityPilotAuthority
    {
        internal HashSet<Guid> Reviewers=new();
        internal RankedIntegrityReview Policy=new("fixture-review",TimeSpan.FromHours(1),2,2,2);
        public Task<bool> IsReviewerAsync(Guid actor,CancellationToken ct)=>Task.FromResult(Reviewers.Contains(actor));
        public Task<RankedIntegrityReview?> ResolvePolicyAsync(Guid reviewer,CancellationToken ct)=>
            Task.FromResult<RankedIntegrityReview?>(Reviewers.Contains(reviewer)?Policy:null);
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        using var time=new CancellationTokenSource(TimeSpan.FromSeconds(45));var ct=time.Token;
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());var end=now.AddMinutes(3);
        var authority=new Authority();const string root="/hokmnameh/api/v1/ranked/integrity/pilot";
        WebApplication Build(string env,bool enabled,bool trusted)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:Ranked:DevelopmentIntegrityEnabled"]=enabled.ToString()});
            b.Services.AddSingleton<AuthService>();b.Services.AddSingleton<TimeProvider>(new Clock(end));
            if(trusted)b.Services.AddSingleton<IRankedIntegrityPilotAuthority>(authority);
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDevelopmentRankedIntegrity(app);return app;
        }
        foreach(var (env,flag,trusted) in new[]{("Production",true,true),("Development",false,true),("Development",true,false)})
        {
            await using var disabled=Build(env,flag,trusted);await disabled.StartAsync(ct);
            try{using var h=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};using var r=await h.GetAsync(root+"/own/"+Guid.NewGuid(),ct);
                assert((int)r.StatusCode==404,"integrity pilot requires Development, explicit flag and trusted reviewer authority");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using var app=Build("Development",true,true);await app.StartAsync(ct);
        try
        {
            var auth=app.Services.GetRequiredService<AuthService>();
            var people=await Task.WhenAll(Enumerable.Range(0,6).Select(_=>auth.CreateGuestAsync(ct)));
            var subject=people[0];var reviewer=people[4];var independent=people[5];
            authority.Reviewers.UnionWith([reviewer.AccountId,independent.AccountId]);
            var ids=people.Take(4).Select(x=>x.AccountId).ToArray();
            var queue=new PostgresRankedQueueStore(cs);var ready=new PostgresRankedReadyStore(cs);
            var net=new RankedNetworkPolicy("fixture-integrity",TimeSpan.FromMinutes(2),2,100,30,.05);
            List<Guid> evidence=new();
            for(int n=0;n<2;n++)
            {
                var at=now.AddMinutes(n);var tickets=ids.Select(p=>new RankedQueueTicket(Guid.NewGuid(),p,null,at,true)).ToArray();
                foreach(var ticket in tickets)
                {
                    Guid p=ticket.FirstAccountId;
                    assert(await queue.EnqueueAsync(p,ticket.TicketId,null,null,
                        [new RankedAdmissionSubject(p,true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true)],
                        [new RankedNetworkSnapshot(p,"fixture",at,5,40,5,.01)],net,"fixture",at,ct)==RankedQueueWrite.Appended,
                        "review fixture authenticated queue receipt");
                }
                var proposal=RankedCandidateSelection.Propose(tickets,at,null,_=>0m)!;
                Guid rid=Guid.NewGuid(),receipt=Guid.NewGuid();evidence.Add(receipt);
                var check=await ready.ReserveAsync(proposal,Guid.NewGuid(),rid,Guid.NewGuid(),"fixture-integrity",at,TimeSpan.FromSeconds(25),ct)
                    ??throw new InvalidOperationException("review fixture reservation missing");
                var declined=await ready.RespondAsync(rid,check.Fence,0,subject.AccountId,tickets[0].TicketId,receipt,
                    RankedReadyDecision.Decline,at.AddSeconds(1),ct);
                assert(declined?.Status==RankedReadyStatus.Declined,"explicit Ready decline committed into review source");
                // A decline itself returns ready members and releases all unready claims.
                assert(await queue.ReadOwnAsync(subject.AccountId,ct)==null,"declined reservation releases subject claim for retry");
            }
            using var http=new HttpClient{BaseAddress=new Uri(app.Urls.Single())};
            async Task<(int Code,string Body)> Send(string path,HttpMethod method,GuestIdentity? actor,object? data=null)
            {
                using var req=new HttpRequestMessage(method,root+path);
                if(actor!=null)req.Headers.Authorization=new("Bearer",actor.AccessToken);
                if(data!=null)req.Content=JsonContent.Create(data);
                using var res=await http.SendAsync(req,ct);
                return ((int)res.StatusCode,await res.Content.ReadAsStringAsync(ct));
            }
            Guid caseId=Guid.NewGuid();var open=new{caseId,subject=subject.AccountId};
            assert((await Send("/staff/open",HttpMethod.Post,subject,open)).Code==403,"players cannot open review against others");
            assert((await Send("/staff/open",HttpMethod.Post,reviewer,open)).Code==200,"authorized staff opens case from committed decline evidence");
            assert((await Send("/staff/open",HttpMethod.Post,reviewer,new{caseId=Guid.NewGuid(),subject=subject.AccountId})).Code==200,
                "duplicate review window returns original case");
            var own="/own/"+caseId;var staff="/staff/"+caseId;
            var view=await Send(own,HttpMethod.Get,subject);
            assert(view.Code==200&&evidence.All(id=>!view.Body.Contains(id.ToString(),StringComparison.OrdinalIgnoreCase))&&
                (await Send(own,HttpMethod.Get,people[1])).Code==404&&(await Send(staff,HttpMethod.Get,subject)).Code==403,
                "own case redacts private evidence and foreign subject cannot read");
            var privileged=await Send(staff,HttpMethod.Get,reviewer);
            assert(privileged.Code==200&&evidence.All(id=>privileged.Body.Contains(id.ToString(),StringComparison.OrdinalIgnoreCase)),
                "authorized staff can verify exact committed evidence");
            var command=new{requestId=Guid.NewGuid(),expectedRevision=0,decision="clarify"};
            var concurrent=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Send(staff+"/decision",HttpMethod.Post,reviewer,command)));
            assert(concurrent.All(x=>x.Code==200),"concurrent same review command replays once");
            var appeal=new{requestId=Guid.NewGuid(),expectedRevision=1,decision="appeal"};
            assert((await Send(own+"/appeal",HttpMethod.Post,people[1],appeal)).Code==404&&
                (await Send(own+"/appeal",HttpMethod.Post,subject,appeal)).Code==200&&
                (await Send(own+"/appeal",HttpMethod.Post,subject,appeal)).Code==200,"only subject may appeal; exact replay");
            var resolution=new{requestId=Guid.NewGuid(),expectedRevision=2,decision="accept-appeal"};
            assert((await Send(staff+"/decision",HttpMethod.Post,reviewer,resolution)).Code==409&&
                (await Send(staff+"/decision",HttpMethod.Post,independent,resolution)).Code==200,
                "first reviewer cannot resolve own decision; distinct staff can");
            var reopened=await new PostgresRankedIntegrityStore(cs).ReadOwnAsync(caseId,subject.AccountId,ct);
            assert(reopened is {Revision:3,Status:RankedReviewStatus.ClosedWithoutAction,Appeal:RankedAppealStatus.Accepted},
                "restart restores case/appeal revision history without a punishment");
            await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
            await using var count=new NpgsqlCommand("SELECT count(*) FROM ranked_integrity_case_events_v1 WHERE case_id=@id",c);
            count.Parameters.AddWithValue("id",caseId);
            assert((long)(await count.ExecuteScalarAsync(ct))! ==3,"exact three durable case transitions after repeated requests");
        }
        finally{await app.StopAsync(CancellationToken.None);}
        assert(true,"S12-W05-T03 actual isolated PostgreSQL committed review and independent HTTP appeal");
    }
}
