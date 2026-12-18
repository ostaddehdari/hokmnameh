using System.Text.Json;
using Hokmnameh.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RankedDashboardPostgresSmoke
{
    private sealed class Clock(DateTimeOffset at):TimeProvider
    {public override DateTimeOffset GetUtcNow()=>at;}
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        using var time=new CancellationTokenSource(TimeSpan.FromSeconds(40));var ct=time.Token;
        // A test-only historical window avoids overlap with queue-load exercises.
        var now=DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var store=new PostgresRankedKpiStore(cs);var empty=await store.ReadAsync(now.AddDays(-1),now,ct);
        assert(empty.QueueReceipts==0&&empty.CalibrationReceipts==0,"empty KPI window does not generate data");
        var q=new RankedQueueMetric(Guid.NewGuid(),"Solo","fixture","bronze",now.AddMinutes(-3),now.AddMinutes(-2),
            RankedLineupKind.Solo4,true,.6);
        var q2=q with{TicketId=Guid.NewGuid(),ObservedUntil=now.AddMinutes(-1),MatchedKind=null,ReadyAccepted=null,FavoredSide=null};
        assert(await store.RecordQueueAsync(q,ct)&&await store.RecordQueueAsync(q,ct)&&
            !await store.RecordQueueAsync(q with{FavoredSide=.7},ct)&&await store.RecordQueueAsync(q2,ct),
            "immutable queue receipt replay exact; changed evidence rejected");
        var match=new RankedCalibrationReceipt(Guid.NewGuid(),RankedLineupKind.Solo4,"fixture-band",.6,0);
        assert(await store.RecordCalibrationAsync(match,now.AddMinutes(-1),ct)&&
            await store.RecordCalibrationAsync(match,now.AddMinutes(-1),ct)&&
            !await store.RecordCalibrationAsync(match with{WinningTeam=1},now.AddMinutes(-1),ct),
            "immutable adjudicated calibration receipt replay");
        var excluded=q with{TicketId=Guid.NewGuid(),EnqueuedAt=now.AddMinutes(-2),ObservedUntil=now};
        assert(await store.RecordQueueAsync(excluded,ct),"exclusive report end fixture written");
        var result=await new PostgresRankedKpiStore(cs).ReadAsync(now.AddDays(-1),now,ct);
        var row=result.Queue.Single();var k=result.Calibration.Single();
        assert(result.QueueReceipts==2&&result.CalibrationReceipts==1&&row.Matched==1&&row.Unmatched==1&&
            row.MatchedWaitP50Seconds==60&&row.MatchedWaitP95Seconds==60&&row.ReadyAcceptanceRate==1&&
            Math.Abs(k.BrierScore-.16)<1e-9,"real PostgreSQL KPI dashboard window aggregate excludes end boundary");
        WebApplication Build(string env,bool enabled)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:Ranked:DevelopmentDashboardEnabled"]=enabled.ToString()});
            b.Services.AddSingleton<TimeProvider>(new Clock(now));b.Services.AddRateLimiter(o=>
                o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseRateLimiter();
            // Synthetic admin predicate only in this fixture. Actual app supplies AdminPortal.TrySession.
            RankedDashboardEndpoints.Map(app,r=>r.Headers.ContainsKey("X-Fixture-Authorized"));
            return app;
        }
        foreach(var (env,flag) in new[]{("Production",true),("Development",false)})
        {
            await using var disabled=Build(env,flag);await disabled.StartAsync(ct);
            try{using var client=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};
                using var response=await client.GetAsync(RankedDashboardEndpoints.Path,ct);
                assert((int)response.StatusCode==404,"ranked dashboard closed without development and explicit flag");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using var app=Build("Development",true);await app.StartAsync(ct);
        try
        {
            using var client=new HttpClient{BaseAddress=new Uri(app.Urls.Single())};
            using var deny=await client.GetAsync(RankedDashboardEndpoints.Path+"/data",ct);
            assert((int)deny.StatusCode==401,"ranked KPI data requires admin");
            client.DefaultRequestHeaders.Add("X-Fixture-Authorized","yes");
            using var data=await client.GetAsync(RankedDashboardEndpoints.Path+"/data?hours=24",ct);
            var jsonText=await data.Content.ReadAsStringAsync(ct);using var j=JsonDocument.Parse(jsonText);
            assert(data.IsSuccessStatusCode&&data.Headers.CacheControl?.NoStore==true&&
                j.RootElement.GetProperty("queueReceipts").GetInt32()==2&&
                !jsonText.Contains(q.TicketId.ToString(),StringComparison.OrdinalIgnoreCase)&&
                !jsonText.Contains(match.MatchId.ToString(),StringComparison.OrdinalIgnoreCase),
                "admin JSON shows aggregates only and is non-cacheable");
            using var html=await client.GetAsync(RankedDashboardEndpoints.Path+"?hours=24",ct);
            var page=await html.Content.ReadAsStringAsync(ct);
            assert(html.IsSuccessStatusCode&&page.Contains("fixture-band")&&page.Contains("Brier")&&page.Contains("P95")&&
                !page.Contains(q.TicketId.ToString(),StringComparison.OrdinalIgnoreCase),"admin HTML renders the same aggregate");
            using var invalid=await client.GetAsync(RankedDashboardEndpoints.Path+"?hours=2",ct);
            assert((int)invalid.StatusCode==400,"KPI window is bounded");
        }
        finally{await app.StopAsync(CancellationToken.None);}
        assert(true,"S07-W07-T03 isolated durable KPI receipts and admin dashboard HTTP");
    }
}
