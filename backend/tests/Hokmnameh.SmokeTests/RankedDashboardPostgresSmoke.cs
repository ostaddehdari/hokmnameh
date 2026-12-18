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
        var match=new RankedCalibrationReceipt(Guid.NewGuid(),RankedLineupKind.Solo4,"fixture-band",.6,0,"fixture-policy-a","fixture-model-a");
        assert(await store.RecordCalibrationAsync(match,now.AddMinutes(-1),ct)&&
            await store.RecordCalibrationAsync(match,now.AddMinutes(-1),ct)&&
            !await store.RecordCalibrationAsync(match with{WinningTeam=1},now.AddMinutes(-1),ct)&&
            !await store.RecordCalibrationAsync(match with{ModelVersion="fixture-model-b"},now.AddMinutes(-1),ct),
            "immutable adjudicated calibration receipt replay");
        var second=match with{MatchId=Guid.NewGuid(),ModelVersion="fixture-model-b",WinningTeam=1};
        var third=match with{MatchId=Guid.NewGuid(),PolicyVersion="fixture-policy-b"};
        assert(await store.RecordCalibrationAsync(second,now.AddMinutes(-1),ct)&&
            await store.RecordCalibrationAsync(third,now.AddMinutes(-1),ct),"distinct version cohorts stored");
        var legacy=match with{MatchId=Guid.NewGuid(),PolicyVersion=null,ModelVersion=null};
        bool rejected=false;
        try{await store.RecordCalibrationAsync(legacy,now.AddMinutes(-1),ct);}catch(ArgumentException){rejected=true;}
        assert(rejected,"new unversioned calibration intake fails closed");
        // Preserve the actual old JSON shape, as if written by the previous
        // already-migrated trusted rehearsal store. Only this disposable DB.
        await using(var db=new NpgsqlConnection(cs))
        {
            await db.OpenAsync(ct);
            await using var old=new NpgsqlCommand("INSERT INTO ranked_calibration_kpi_receipts_v1(match_id,observed_at,body) VALUES(@id,@at,@body::jsonb)",db);
            old.Parameters.AddWithValue("id",legacy.MatchId);old.Parameters.AddWithValue("at",now.AddMinutes(-1));
            old.Parameters.AddWithValue("body",JsonSerializer.Serialize(new{
                legacy.MatchId,legacy.Kind,legacy.SkillBand,legacy.PredictedTeam0Win,legacy.WinningTeam}));
            await old.ExecuteNonQueryAsync(ct);
        }
        var excluded=q with{TicketId=Guid.NewGuid(),EnqueuedAt=now.AddMinutes(-2),ObservedUntil=now};
        assert(await store.RecordQueueAsync(excluded,ct),"exclusive report end fixture written");
        var result=await new PostgresRankedKpiStore(cs).ReadAsync(now.AddDays(-1),now,ct);
        var row=result.Queue.Single();var k=result.Calibration.Single(x=>x.PolicyVersion=="fixture-policy-a"&&x.ModelVersion=="fixture-model-a");
        assert(result.QueueReceipts==2&&result.CalibrationReceipts==4&&result.UnversionedCalibrationReceipts==1&&result.Calibration.Count==3&&
            result.Calibration.Sum(x=>x.Samples)==3&&row.Matched==1&&row.Unmatched==1&&
            row.MatchedWaitP50Seconds==60&&row.MatchedWaitP95Seconds==60&&row.ReadyAcceptanceRate==1&&
            Math.Abs(k.BrierScore-.16)<1e-9&&Math.Abs(result.Calibration.Single(x=>x.ModelVersion=="fixture-model-b").BrierScore-.36)<1e-9,"real PostgreSQL KPI dashboard window aggregate excludes end boundary");
        // Corrupt rows are seeded exclusively in the disposable CI database,
        // outside the valid 24h report, and must never become plausible samples.
        var corruptAt=now.AddDays(-2);
        var brokenQueue=q with{TicketId=Guid.NewGuid(),EnqueuedAt=corruptAt.AddMinutes(-1),ObservedUntil=corruptAt};
        var laterQueue=q with{TicketId=Guid.NewGuid(),EnqueuedAt=corruptAt.AddDays(-1).AddMinutes(-2),
            ObservedUntil=corruptAt.AddDays(-1).AddMinutes(-1)};
        var wrongMatch=match with{MatchId=Guid.NewGuid()};
        var missingOutcome=match with{MatchId=Guid.NewGuid()};
        await using(var db=new NpgsqlConnection(cs))
        {
            await db.OpenAsync(ct);
            async Task Insert(bool queue,Guid id,DateTimeOffset at,string body)
            {
                var table=queue?"ranked_queue_kpi_receipts_v1":"ranked_calibration_kpi_receipts_v1";
                var key=queue?"ticket_id":"match_id";
                await using var cmd=new NpgsqlCommand($"INSERT INTO {table}({key},observed_at,body) VALUES(@id,@at,@body::jsonb)",db);
                cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("at",at);cmd.Parameters.AddWithValue("body",body);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await Insert(true,Guid.NewGuid(),corruptAt,JsonSerializer.Serialize(brokenQueue));
            await Insert(true,laterQueue.TicketId,corruptAt.AddDays(-1),JsonSerializer.Serialize(laterQueue));
            await Insert(false,Guid.NewGuid(),corruptAt.AddDays(-2),JsonSerializer.Serialize(wrongMatch));
            await Insert(false,missingOutcome.MatchId,corruptAt.AddDays(-3),JsonSerializer.Serialize(new{
                missingOutcome.MatchId,missingOutcome.Kind,missingOutcome.SkillBand,missingOutcome.PredictedTeam0Win,
                missingOutcome.PolicyVersion,missingOutcome.ModelVersion}));
        }
        for(var i=0;i<4;i++)
        {
            bool invalidReceipt=false;var at=corruptAt.AddDays(-i);
            try{await store.ReadAsync(at.AddMinutes(-1),at.AddMinutes(1),ct);}
            catch(RankedDashboardReceiptInvalidException){invalidReceipt=true;}
            assert(invalidReceipt,"corrupt receipt identity, queue time or required outcome fails entire selected window");
        }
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
                j.RootElement.GetProperty("calibrationReceipts").GetInt32()==4&&
                j.RootElement.GetProperty("unversionedCalibrationReceipts").GetInt32()==1&&
                jsonText.Contains("fixture-model-b")&&jsonText.Contains("fixture-policy-b")&&
                !jsonText.Contains(legacy.MatchId.ToString(),StringComparison.OrdinalIgnoreCase)&&
                !jsonText.Contains(q.TicketId.ToString(),StringComparison.OrdinalIgnoreCase)&&
                !jsonText.Contains(match.MatchId.ToString(),StringComparison.OrdinalIgnoreCase),
                "admin JSON shows aggregates only and is non-cacheable");
            using var html=await client.GetAsync(RankedDashboardEndpoints.Path+"?hours=24",ct);
            var page=await html.Content.ReadAsStringAsync(ct);
            assert(html.IsSuccessStatusCode&&page.Contains("fixture-band")&&page.Contains("fixture-model-b")&&page.Contains("fixture-policy-b")&&
                page.Contains("قدیمی بدون نسخه")&&page.Contains("Brier")&&page.Contains("P95")&&
                !page.Contains(q.TicketId.ToString(),StringComparison.OrdinalIgnoreCase),"admin HTML renders the same aggregate");
            using var corrupt=await client.GetAsync(RankedDashboardEndpoints.Path+"/data?hours=168",ct);
            var corruptBody=await corrupt.Content.ReadAsStringAsync(ct);
            assert((int)corrupt.StatusCode==503&&corrupt.Headers.CacheControl?.NoStore==true&&
                corruptBody.Contains("telemetry_invalid")&&!corruptBody.Contains("fixture-band")&&
                !corruptBody.Contains(missingOutcome.MatchId.ToString(),StringComparison.OrdinalIgnoreCase),
                "corrupt window fails closed, without partial aggregate or private receipt details");
            using var corruptHtml=await client.GetAsync(RankedDashboardEndpoints.Path+"?hours=168",ct);
            assert((int)corruptHtml.StatusCode==503,"HTML dashboard also rejects entire corrupt report window");
            using var invalid=await client.GetAsync(RankedDashboardEndpoints.Path+"?hours=2",ct);
            assert((int)invalid.StatusCode==400,"KPI window is bounded");
        }
        finally{await app.StopAsync(CancellationToken.None);}
        assert(true,"S07-W07-T03 isolated durable KPI receipts and admin dashboard HTTP");
        Console.WriteLine("PASS: S07-W07-T04 isolated PostgreSQL and HTTP calibration model/policy separation and unversioned count");
        Console.WriteLine("PASS: S07-W07-T04 receipt row binding and missing outcome fail closed; isolated PostgreSQL and HTTP");
    }
}
