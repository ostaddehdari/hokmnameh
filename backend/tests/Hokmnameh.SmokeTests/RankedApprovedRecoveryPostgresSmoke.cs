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

internal static class RankedApprovedRecoveryPostgresSmoke
{
    private sealed class Authority:IRankedBehaviorAuthority
    {
        internal HashSet<RankedBehaviorLedgerReceipt> Behavior=[];
        internal HashSet<RankedApprovedRecovery> Decisions=[];
        internal HashSet<RankedVerifiedRecoveryCompletion> Completions=[];
        public Task<bool> VerifyBehaviorAsync(RankedBehaviorLedgerReceipt x,CancellationToken ct)=>Task.FromResult(Behavior.Contains(x));
        public Task<bool> VerifyDecisionAsync(RankedApprovedRecovery x,CancellationToken ct)=>Task.FromResult(Decisions.Contains(x));
        public Task<bool> VerifyFullHumanCompletionAsync(RankedVerifiedRecoveryCompletion x,CancellationToken ct)=>Task.FromResult(Completions.Contains(x));
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);if(parsed.Database!="hokmnameh_ci"||parsed.Host is not("localhost" or "127.0.0.1"))return;
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var auth=new AuthService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs}).Build());
        var people=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>auth.CreateGuestAsync(CancellationToken.None)));
        var users=people.Select(x=>x.AccountId).ToArray();var reviewer=Guid.NewGuid();
        var authority=new Authority();var moderation=new RankedBehaviorModeration(cs,authority);
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        async Task Exec(string sql,params (string Name,object Value)[] args)
        {await using var cmd=new NpgsqlCommand(sql,c);foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);await cmd.ExecuteNonQueryAsync();}
        async Task<Guid> Game(string mode)
        {
            var m=Guid.NewGuid();
            await Exec("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_checksum)
                VALUES(@m,'iranian-hokm-classic-v1',@mode,@start,@end,0,'synthetic-recovery-fixture')
                """,("m",m),("mode",mode),("start",now.AddMinutes(-10)),("end",now.AddMinutes(-1)));
            for(short i=0;i<4;i++)await Exec("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",("m",m),("a",users[i]),("s",i));
            return m;
        }
        var match=await Game("ranked");var result=Guid.NewGuid();
        var first=RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked",match,users[0],0,result,100,10,false);
        var report=RankedBehaviorLedgerReceipt.FromVerifiedReport("ranked",match,users[1],1,Guid.NewGuid(),Guid.NewGuid(),reviewer);
        var interrupted=RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked",match,users[2],2,result,100,null,false);
        assert(await moderation.ApplyAsync(first)==RankedBehaviorWriteDecision.Conflict,"unverified terminal evidence cannot enter behavior ledger");
        authority.Behavior.UnionWith(new[]{first,report,interrupted});
        foreach(var fact in authority.Behavior)assert(await moderation.ApplyAsync(fact)==RankedBehaviorWriteDecision.AppendOrigin,"trusted canonical behavior stored");
        RankedApprovedRecovery Decision(int i,RankedBehaviorLedgerReceipt fact,string reason,int n)=>new(
            new(new(users[i],Guid.NewGuid(),"fixture-approved-recovery-v1",now.AddHours(-1),now.AddHours(1),n),reviewer,reason),
            fact.Original.Key,Guid.NewGuid());
        var d0=Decision(0,first,"explicit_leave",2);var d1=Decision(1,report,"verified_report",2);
        var bad=Decision(2,interrupted,"explicit_leave",1);authority.Decisions.Add(bad);
        assert(await moderation.RestrictAsync(d0)==RankedRecoveryWrite.Conflict&&await moderation.RestrictAsync(bad)==RankedRecoveryWrite.Conflict,
            "no unapproved decision or punishment from interrupted transport");
        authority.Decisions.UnionWith(new[]{d0,d1});
        var queue=new PostgresRankedQueueStore(cs);var tickets=users.Select(u=>new RankedQueueTicket(Guid.NewGuid(),u,null,now,true)).ToArray();
        Task<RankedQueueWrite> Join(int i)=>queue.EnqueueAsync(users[i],tickets[i].TicketId,null,null,
            [new(users[i],true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true)],
            [new(users[i],"fixture",now,5,40,5,.01)],new("fixture-recovery",TimeSpan.FromMinutes(2),2,100,30,.05),"fixture",now);
        assert(await Join(1)==RankedQueueWrite.Appended,"previously queued account before approved restriction");
        var race=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>moderation.RestrictAsync(d0)));
        assert(race.Count(x=>x==RankedRecoveryWrite.Appended)==1&&race.Count(x=>x==RankedRecoveryWrite.AlreadyRecorded)==3&&
            await moderation.RestrictAsync(d1)==RankedRecoveryWrite.Appended,"approved restriction binds once to canonical origin");
        assert(await Join(0)==RankedQueueWrite.AdmissionRejected,"real durable queue rejects active approved restriction");
        var copy=d0 with{Decision=d0.Decision with{Window=d0.Decision.Window with{DecisionId=Guid.NewGuid()}}};
        authority.Decisions.Add(copy);assert(await moderation.RestrictAsync(copy)==RankedRecoveryWrite.Conflict,"same origin cannot issue overlapping sanctions");
        var w=d0.Decision.Window;var comp0=new RankedVerifiedRecoveryCompletion(users[0],w.DecisionId,await Game("free"),Guid.NewGuid(),w.PolicyVersion);
        var comp1=comp0 with{MatchId=await Game("free"),AdjudicationId=Guid.NewGuid()};
        var practice=comp0 with{MatchId=await Game("practice"),AdjudicationId=Guid.NewGuid()};authority.Completions.Add(practice);
        assert(await moderation.CompleteAsync(comp0)==RankedRecoveryWrite.Conflict&&await moderation.CompleteAsync(practice)==RankedRecoveryWrite.Conflict&&
            await new PostgresRankedRecoveryStore(cs).RecordCompletionAsync(comp0.AccountId,comp0.DecisionId,comp0.MatchId,comp0.AdjudicationId,comp0.PolicyVersion)==RankedRecoveryWrite.Conflict,
            "unverified, practice and legacy completion bypass cannot lift bound restriction");
        authority.Completions.UnionWith(new[]{comp0,comp1});
        assert(await moderation.CompleteAsync(comp0)==RankedRecoveryWrite.Appended&&await moderation.CompleteAsync(comp0)==RankedRecoveryWrite.AlreadyRecorded&&
            await Join(0)==RankedQueueWrite.AdmissionRejected,"one full human completion is not two");
        assert(await moderation.CompleteAsync(comp1)==RankedRecoveryWrite.Appended&&await Join(0)==RankedQueueWrite.Appended,
            "two distinct verified full-human free completions allow queue again");
        assert(await Join(2)==RankedQueueWrite.Appended,"interrupted transport is not explicit leave" );
        assert(await Join(3)==RankedQueueWrite.Appended,"unrestricted account queue");
        var proposal=RankedCandidateSelection.Propose(tickets,now,null,_=>0m)!;
        var ready=new PostgresRankedReadyStore(cs);
        assert(await ready.ReserveAsync(proposal,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),"fixture",now,TimeSpan.FromSeconds(30))==null,
            "already queued restricted account cannot enter new Ready check");
        var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs,["Hokm:Ranked:DevelopmentRecoveryEnabled"]="true"});
        b.Services.AddSingleton<AuthService>();b.Services.AddSingleton<IRankedBehaviorAuthority>(authority);
        b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
        await using var host=b.Build();host.UseRouting();host.UseRateLimiter();host.MapGroup("/hokmnameh").MapDevelopmentRankedRecovery(host);await host.StartAsync();
        try
        {
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};const string path="/hokmnameh/api/v1/ranked/recovery/pilot/own";
            async Task<HttpResponseMessage> Send(GuestIdentity actor,HttpMethod method,string url,object? obj=null)
            {
                using var req=new HttpRequestMessage(method,url);req.Headers.Authorization=new("Bearer",actor.AccessToken);
                if(obj!=null)req.Content=JsonContent.Create(obj);return await http.SendAsync(req);
            }
            using var denied=await http.GetAsync(path);assert((int)denied.StatusCode==401,"recovery history requires bearer");
            using var own=await Send(people[1],HttpMethod.Get,path);using var body=JsonDocument.Parse(await own.Content.ReadAsStringAsync());
            var id=d1.Decision.Window.DecisionId;
            assert(own.IsSuccessStatusCode&&own.Headers.CacheControl?.NoStore==true&&body.RootElement.GetProperty("recovery").GetProperty("decisionId").GetGuid()==id,
                "subject sees policy and own recovery only");
            using var spoof=await Send(people[2],HttpMethod.Get,path+"?accountId="+users[1]);
            using var spoofData=JsonDocument.Parse(await spoof.Content.ReadAsStringAsync());
            assert(spoofData.RootElement.GetProperty("recovery").ValueKind==JsonValueKind.Null,"subject query spoof does not expose another decision");
            var request=Guid.NewGuid();string appeal=path+"/"+id+"/appeal";var dto=new{requestId=request,reason="evidence",accountId=users[1]};
            using var foreign=await Send(people[2],HttpMethod.Post,appeal,dto);assert((int)foreign.StatusCode==409,"foreign appeal rejected");
            using var accepted=await Send(people[1],HttpMethod.Post,appeal,dto);using var replay=await Send(people[1],HttpMethod.Post,appeal,dto);
            assert(accepted.IsSuccessStatusCode&&replay.IsSuccessStatusCode,"own appeal durable exact replay");
            var correction=RankedBehaviorLedgerReceipt.FromHumanCorrection(report.Original,Guid.NewGuid(),Guid.NewGuid(),RankedBehaviorCorrectionReason.ReviewOverturned);
            assert(await moderation.ApplyAsync(correction)==RankedBehaviorWriteDecision.Conflict,"untrusted correction cannot lift restriction");
            authority.Behavior.Add(correction);assert(await moderation.ApplyAsync(correction)==RankedBehaviorWriteDecision.AppendCorrection,"independent reviewer overturns origin");
            assert(await new PostgresRankedRecoveryStore(cs).ReadAuthorizedAsync(users[1],id,now) is {Status:RankedRecoveryStatus.Overturned},
                "overturned origin visibly releases recovery without deleting history");
        }
        finally{await host.StopAsync();}
        assert(await ready.ReserveAsync(proposal,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),"fixture",now,TimeSpan.FromSeconds(30))!=null,
            "approved correction releases gate; four eligible queued humans may enter Ready");
        Console.WriteLine("PASS: S07-W03-T01/T02 authorized behavior, bound recovery, durable appeal, queue/Ready and human correction");
    }
}
