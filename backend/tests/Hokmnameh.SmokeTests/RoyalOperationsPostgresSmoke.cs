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

internal static class RoyalOperationsPostgresSmoke
{
    private sealed class Authority:IRoyalOperationsAuthority
    {
        internal Guid Admin,Player;
        internal volatile bool Clear;
        public Task<bool> IsAdminAsync(Guid actor,CancellationToken ct)=>Task.FromResult(actor==Admin);
        public bool? ReadReviewHold(NpgsqlConnection c,NpgsqlTransaction tx,RoyalRewardKey key)=>
            key.AccountId==Player&&Clear?false:null;
    }
    internal static async Task RunAsync(string cs,RoyalContentRevision story,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        using var time=new CancellationTokenSource(TimeSpan.FromSeconds(75));var ct=time.Token;
        var authority=new Authority();const string root="/hokmnameh/api/v1/royal/operations/pilot";
        WebApplication Build(string env,bool enabled,bool trusted)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:Royal:DevelopmentOperationsEnabled"]=enabled.ToString(),
                ["Hokm:Royal:DevelopmentOperationsIntervalSeconds"]="1",["Hokm:Royal:DevelopmentWarningAgeSeconds"]="60"});
            b.Services.AddSingleton<AuthService>();if(trusted)b.Services.AddSingleton<IRoyalOperationsAuthority>(authority);
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            b.AddDevelopmentRoyalOperations();var app=b.Build();app.UseRouting();app.UseRateLimiter();
            app.MapGroup("/hokmnameh").MapDevelopmentRoyalOperations(app);
            RoyalOperationsEndpoints.MapAdminView(app,r=>r.Headers.ContainsKey("X-Fixture-Admin"));
            return app;
        }
        foreach(var (env,flag,trusted) in new[]{("Production",true,true),("Development",false,true),("Development",true,false)})
        {
            await using var disabled=Build(env,flag,trusted);await disabled.StartAsync(ct);
            try{using var h=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};using var r=await h.GetAsync(root+"/notifications",ct);
                assert((int)r.StatusCode==404,"Royal operations require explicit development flag and trusted authority");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var key=new RoyalContentRevision("CROWN_GOLD_01","fixture-ops-v1");var reward=new RoyalCosmeticDefinition(new("fixture-ops-frame","1"),RoyalCosmeticKind.Frame,"fixture_ops_frame");
        var collection=new RoyalPublishedCollection(key.Id,key.Revision,["fixture-ops-piece"],story,reward.Reference);
        var registry=new PostgresRoyalRegistry(cs);
        assert(registry.Publish(collection,reward,new(key,Guid.NewGuid(),now))==RoyalPublicationDecision.InsertRevision&&registry.Read(key)?.Paused==true,
            "ops fixture begins published but paused");
        await using var app=Build("Development",true,true);await app.StartAsync(ct);
        try
        {
            var auth=app.Services.GetRequiredService<AuthService>();var people=await Task.WhenAll(Enumerable.Range(0,5).Select(_=>auth.CreateGuestAsync(ct)));
            var player=people[0];var admin=people[4];authority.Player=player.AccountId;authority.Admin=admin.AccountId;
            using var http=new HttpClient{BaseAddress=new Uri(app.Urls.Single())};
            async Task<(int Code,string Body)> Send(string path,HttpMethod method,GuestIdentity? actor,object? data=null)
            {
                using var req=new HttpRequestMessage(method,root+path);if(actor!=null)req.Headers.Authorization=new("Bearer",actor.AccessToken);
                if(data!=null)req.Content=JsonContent.Create(data);using var res=await http.SendAsync(req,ct);
                return ((int)res.StatusCode,await res.Content.ReadAsStringAsync(ct));
            }
            Guid evidence=Guid.NewGuid();var activate=new{evidenceId=evidence,collectionId=key.Id,revision=key.Revision,expectedVersion=1,target="active",reason="isolated operations fixture"};
            assert((await Send("/notifications",HttpMethod.Get,null)).Code==401&&
                (await Send("/staff/monitor",HttpMethod.Get,player)).Code==403&&
                (await Send("/staff/availability",HttpMethod.Post,player,activate)).Code==403,
                "anonymous feed and foreign staff mutations rejected");
            assert((await Send("/staff/availability",HttpMethod.Post,admin,activate)).Code==200&&
                (await Send("/staff/availability",HttpMethod.Post,admin,activate)).Code==200,
                "authorized activate and exact idempotent replay");
            var altered=await Send("/staff/availability",HttpMethod.Post,admin,new{evidenceId=Guid.NewGuid(),collectionId=key.Id,revision=key.Revision,expectedVersion=1,target="paused",reason="stale"});
            assert(altered.Code==409,"stale lifecycle revision cannot change availability");
            await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
            async Task Exec(string sql,params (string Name,object Value)[] args)
            {await using var cmd=new NpgsqlCommand(sql,c);foreach(var a in args)cmd.Parameters.AddWithValue(a.Name,a.Value);await cmd.ExecuteNonQueryAsync(ct);}
            async Task<long> Count(string sql,params (string Name,object Value)[] args)
            {await using var cmd=new NpgsqlCommand(sql,c);foreach(var a in args)cmd.Parameters.AddWithValue(a.Name,a.Value);return (long)(await cmd.ExecuteScalarAsync(ct))!;}
            async Task Eventually(Func<Task<bool>> condition,string label)
            {
                for(int i=0;i<100;i++){if(await condition()){assert(true,label);return;}await Task.Delay(150,ct);}
                assert(false,label);
            }
            await Eventually(async()=>await Count("SELECT count(*) FROM royal_content_feed_v1 WHERE evidence_id=@id",("id",evidence))==1,
                "real scheduled worker publishes lifecycle feed once");
            var feed=await Send("/notifications?limit=100",HttpMethod.Get,player);
            using var json=JsonDocument.Parse(feed.Body);
            assert(feed.Code==200&&json.RootElement.GetProperty("items").EnumerateArray().Count(x=>x.GetProperty("revision").GetString()==key.Revision)==1&&
                !feed.Body.Contains(admin.AccountId.ToString(),StringComparison.OrdinalIgnoreCase)&&!feed.Body.Contains(evidence.ToString(),StringComparison.OrdinalIgnoreCase),
                "authenticated in-app notification exposes no admin identity or restricted evidence ID");
            long cursor=json.RootElement.GetProperty("next").GetInt64();
            var pause=new{evidenceId=Guid.NewGuid(),collectionId=key.Id,revision=key.Revision,expectedVersion=2,target="paused",reason="isolated pause"};
            assert((await Send("/staff/availability",HttpMethod.Post,admin,pause)).Code==200,"staff pause audited");
            await Eventually(async()=>await Count("SELECT count(*) FROM royal_content_feed_v1 WHERE evidence_id=@id",("id",pause.evidenceId))==1,
                "pause published independently");
            var tail=await Send("/notifications?after="+cursor,HttpMethod.Get,player);
            using var tailJson=JsonDocument.Parse(tail.Body);
            assert(tailJson.RootElement.GetProperty("items").EnumerateArray().Any(x=>x.GetProperty("revision").GetString()==key.Revision&&x.GetProperty("version").GetInt64()==3),
                "feed cursor recovers later lifecycle event");
            // A finalized synthetic win creates a real award/outbox. The prior
            // pause preserves existing Focus/ownership; base fixture supplies its
            // immutable pre-pause Focus and approved review evidence.
            Guid match=Guid.NewGuid(),resultId=Guid.NewGuid();var begin=now;var ended=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await Exec("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_checksum)
                VALUES(@id,'iranian-hokm-classic-v1','ranked',@begin,@end,0,'synthetic-fixture')
                """,("id",match),("begin",begin),("end",ended));
            for(short i=0;i<4;i++)await Exec("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",
                ("m",match),("a",people[i].AccountId),("s",i));
            var result=new RoyalAdjudicatedMatch(match,resultId,RoyalMatchMode.Ranked,RoyalAdjudicationStatus.Final,begin,ended,0,
                people.Take(4).Select((p,i)=>new RoyalResultSeat(p.AccountId,i%2,true,true,false)).ToArray());
            var review=new RoyalAwardReviewReceipt(Guid.NewGuid(),match,resultId,player.AccountId,"fixture-ops-review",RoyalReviewSignal.None,RoyalReviewDisposition.Cleared,ended);
            var award=new RoyalAwardLedger(cs).ApplyReviewed(player.AccountId,result,new RoyalFocusAtStart(match,player.AccountId,key.Id,key.Revision,1,begin),
                collection,"fixture-ops-review",review);
            assert(award.AwardOutcome?.NewlyCommitted==true,"fixture award triggers scheduled reconciliation");
            var runtime=app.Services.GetRequiredService<RoyalOperationsPilot>().Runtime!;
            await Eventually(()=>Task.FromResult(runtime.Last is {Held:>0}),"unknown review state produces held queue work");
            assert(await Count("SELECT count(*) FROM royal_completions_v1 WHERE account_id=@a AND collection_revision=@rev",("a",player.AccountId),("rev",key.Revision))==0,
                "unknown review cannot create completion");
            authority.Clear=true;
            await Eventually(async()=>await Count("SELECT count(*) FROM royal_award_outbox_v1 WHERE match_id=@m AND delivered_at IS NOT NULL",("m",match))==1,
                "scheduler eventually resolves award with committed authority");
            var ledger=new RoyalRewardLedger(cs,authority.ReadReviewHold);
            assert(ledger.RequestClaim(player.AccountId,collection,reward,Guid.NewGuid())==RoyalClaimStatus.Pending,"fixture account requests valid reward");
            await Eventually(async()=>await Count("SELECT count(*) FROM royal_grant_settlements_v1 WHERE account_id=@a AND collection_revision=@rev",("a",player.AccountId),("rev",key.Revision))==1,
                "scheduler settles one durable grant");
            var second=new RoyalOperationsRuntime(cs,authority,TimeProvider.System,60);
            second.RunOnce(50,ct);runtime.RunOnce(50,ct);
            assert(await Count("SELECT count(*) FROM royal_cosmetic_inventory_v1 WHERE account_id=@a AND reward_id=@id",("a",player.AccountId),("id",reward.Reference.Id))==1,
                "independent worker restart cannot duplicate cosmetic");
            var healthWindow=await RoyalHealthPostgresSmoke.RunAsync(cs,assert);
            var query="?start="+healthWindow.StartInclusive.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture)+
                "&end="+healthWindow.EndExclusive.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
            assert((await Send("/staff/health"+query,HttpMethod.Get,player)).Code==403&&
                (await Send("/staff/health?start=bad",HttpMethod.Get,admin)).Code==400,
                "health report requires staff and bounded closed UTC window");
            var health=await Send("/staff/health"+query,HttpMethod.Get,admin);using var healthJson=JsonDocument.Parse(health.Body);
            assert(health.Code==200&&healthJson.RootElement.GetProperty("awardAccuracy").GetDouble()==0.5&&
                healthJson.RootElement.GetProperty("notificationAnnoyanceRate").GetDouble()==0.5&&
                !health.Body.Contains(player.AccountId.ToString(),StringComparison.OrdinalIgnoreCase),
                "authorized aggregate health route returns actual denominators, never personal rows");
            var monitor=await Send("/staff/monitor",HttpMethod.Get,admin);
            assert(monitor.Code==200&&monitor.Body.Contains("backlog")&&monitor.Body.Contains("alertState")&&
                !monitor.Body.Contains(player.AccountId.ToString()),"aggregate operational monitor excludes user identity");
            using var req=new HttpRequestMessage(HttpMethod.Get,RoyalOperationsEndpoints.AdminPath+query);req.Headers.Add("X-Fixture-Admin","yes");
            using var page=await http.SendAsync(req,ct);
            var pageHtml=await page.Content.ReadAsStringAsync(ct);
            assert(page.IsSuccessStatusCode&&pageHtml.Contains("Royal")&&pageHtml.Contains("50.0%")&&pageHtml.Contains("بیزاری از اعلان"),
                "admin HTML displays calculated metrics and denominators");
        }
        finally{await app.StopAsync(CancellationToken.None);}
        assert(true,"S08-W06-T04/T05 actual scheduled Royal reconciliation, authorized lifecycle and durable authenticated in-app feed");
    }
}
