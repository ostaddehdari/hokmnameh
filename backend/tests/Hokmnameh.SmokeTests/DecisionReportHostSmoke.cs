using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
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

// Real hosted worker and authenticated loopback report routes, with real
// durable room commands in the same process and disposable PostgreSQL.
// Synthetic measurement only; no distributed or production SLA.
internal static class DecisionReportHostSmoke
{
    internal static async Task RunAsync(string cs,string auditKey,Guid terminal,Guid[] accounts,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct=limit.Token;
        var pool=new NpgsqlConnectionStringBuilder(DecisionReportEndpoints.ReportPool(cs));
        assert(pool.ApplicationName=="hokmnameh-decision-reports"&&pool.MaxPoolSize<=4&&pool.MinPoolSize==0&&
            pool.CommandTimeout<=15&&pool.ConnectionString!=cfg.ConnectionString,"report requests and worker receive a distinct bounded database pool");
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
            ["ConnectionStrings:Postgres"]=cs,["Hokm:AuditKeyBase64"]=auditKey,
            ["Hokm:DecisionReports:Enabled"]="true",["Hokm:DecisionReports:ApprovedRevision"]=DecisionReportStore.CoachModel});
        builder.Services.AddSingleton<AuthService>();
        builder.Services.AddRateLimiter(options=>options.AddFixedWindowLimiter("authenticated-command",o=>
        {o.PermitLimit=300;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;}));
        builder.Services.AddDecisionReports(builder.Configuration);
        await using var app=builder.Build();
        app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDecisionReports(app.Services);
        await using var db=new NpgsqlConnection(cs);await db.OpenAsync(ct);
        async Task<string> Session(Guid account)
        {
            // The replay fixture seeds account IDs directly. The real auth
            // contract additionally joins a profile, so supply a synthetic one.
            using(var profile=new NpgsqlCommand("INSERT INTO profiles(account_id,nickname,nickname_normalized) VALUES(@a,@n,@nn) ON CONFLICT(account_id) DO NOTHING",db))
            {var nickname="Guest-"+account.ToString("N")[..8];profile.Parameters.AddWithValue("a",account);profile.Parameters.AddWithValue("n",nickname);profile.Parameters.AddWithValue("nn",nickname.ToLowerInvariant());await profile.ExecuteNonQueryAsync(ct);}
            var bearer=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
            using var cmd=new NpgsqlCommand("INSERT INTO auth_sessions(account_id,token_hash,expires_at) VALUES(@a,@hash,now()+interval '1 hour')",db);
            cmd.Parameters.AddWithValue("a",account);cmd.Parameters.AddWithValue("hash",SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));
            await cmd.ExecuteNonQueryAsync(ct);return bearer;
        }
        var owner=await Session(accounts[0]);var foreign=await Session(accounts[4]);
        // The terminal replay fixture intentionally has minimal identities.
        // Actual gameplay needs real guest registration and progress ledgers.
        var gameAuth=app.Services.GetRequiredService<AuthService>();
        var gameGuests=new List<GuestIdentity>();
        for(int seat=0;seat<4;seat++)gameGuests.Add(await gameAuth.CreateGuestAsync(ct));
        var gamePlayers=gameGuests.Select(g=>g.AccountId).ToArray();
        var id=Guid.NewGuid();
        var authority=new PostgresMatchStore(cs,auditKey,"free");
        var room=new GameRoom(id,id.ToString("N")[..8].ToUpperInvariant(),"free",gamePlayers[0],120,ClassicRules.ImmutableId,eventStore:authority);
        for(int seat=1;seat<4;seat++)room.Join(gamePlayers[seat]);
        var jsonOptions=new JsonSerializerOptions(JsonSerializerDefaults.Web){IncludeFields=true};
        JsonElement State(int seat)=>JsonSerializer.SerializeToElement(room.State(gamePlayers[seat]),jsonOptions);
        long Act()
        {
            var view=State(0).GetProperty("game");
            var phase=(GamePhase)view.GetProperty("phase").GetInt32();
            if(phase==GamePhase.Waiting)
            {
                assert(room.Tick(),"actual independent room advances round");
                view=State(0).GetProperty("game");
                phase=(GamePhase)view.GetProperty("phase").GetInt32();
            }
            int actor=view.GetProperty(phase==GamePhase.ChoosingTrump?"hakem":"turn").GetInt32();
            var own=State(actor);var game=own.GetProperty("game");long version=own.GetProperty("stateVersion").GetInt64();
            if(phase==GamePhase.ChoosingTrump)
                room.ChooseTrump(gamePlayers[actor],new VersionedTrumpRequest(0,Guid.NewGuid(),version));
            else
            {
                assert(phase==GamePhase.Playing,"independent durable game playing");
                var legal=ClassicRules.LegalCards(game.GetProperty("hand").EnumerateArray().Select(x=>x.GetInt32()).ToArray(),game.GetProperty("ledSuit").GetInt32());
                room.Play(gamePlayers[actor],new VersionedPlayRequest(legal[0],Guid.NewGuid(),version));
            }
            long next=State(actor).GetProperty("stateVersion").GetInt64();
            assert(next>version,"game command durably advances monotone cursor");
            return next;
        }
        static double P95(List<double> data)=>data.Order().ElementAt(Math.Clamp((int)Math.Ceiling(data.Count*.95)-1,0,data.Count-1));
        async Task<string?> Status()
        {
            using var cmd=new NpgsqlCommand("SELECT status FROM decision_report_jobs_v1 WHERE match_id=@m AND owner_id=@a AND model_version=@v",db);
            cmd.Parameters.AddWithValue("m",terminal);cmd.Parameters.AddWithValue("a",accounts[0]);cmd.Parameters.AddWithValue("v",DecisionReportStore.CoachModel);
            return (await cmd.ExecuteScalarAsync(ct)) as string;
        }
        await app.StartAsync(ct);
        try
        {
            using var client=new HttpClient{BaseAddress=new Uri(app.Urls.Single()),Timeout=TimeSpan.FromSeconds(20)};
            string Path(Guid match)=>"/hokmnameh/api/v1/rooms/"+match.ToString("D")+"/decision-report";
            async Task<(int Code,string Body,bool NoStore)> Request(Guid match,HttpMethod method,string? token)
            {
                using var req=new HttpRequestMessage(method,Path(match));
                if(token!=null)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
                using var res=await client.SendAsync(req,ct);
                return ((int)res.StatusCode,await res.Content.ReadAsStringAsync(ct),res.Headers.CacheControl?.NoStore==true);
            }
            assert((await Request(terminal,HttpMethod.Get,null)).Code==401&&
                (await Request(terminal,HttpMethod.Post,foreign)).Code==404&&
                (await Request(id,HttpMethod.Post,gameGuests[0].AccessToken)).Code==404&&
                (await Request(id,HttpMethod.Get,gameGuests[0].AccessToken)).Code==404,"actual report endpoints deny anonymous, nonmember, and unfinished game");
            var baseline=new List<double>();var during=new List<double>();
            long cursor=0;
            for(int i=0;i<12;i++)
            {
                var start=Stopwatch.GetTimestamp();cursor=Act();baseline.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            var accepted=await Request(terminal,HttpMethod.Post,owner);
            assert(accepted.Code is 202 or 200&&accepted.NoStore,"actual verified final report admission returns private response");
            var watch=Stopwatch.StartNew();
            // Only classify an action as overlapping the worker if its lease
            // was actually observed in running state immediately before it.
            while(watch.Elapsed<TimeSpan.FromSeconds(100))
            {
                ct.ThrowIfCancellationRequested();
                string? status=await Status();
                if(status=="done")break;
                assert(status is "queued" or "running","durable hosted worker job remains valid");
                if(status=="running"&&during.Count<48)
                {
                    var start=Stopwatch.GetTimestamp();long next=Act();during.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    assert(next>cursor,"independent gameplay continues during actual worker lease");cursor=next;
                }
                else await Task.Delay(10,ct);
            }
            assert(await Status()=="done"&&during.Count>0,"actual hosted worker completes while independent durable turns proceed");
            using(var recovered=authority.LoadRecovery(id)!.Value.Bundle)
                assert(recovered.AuditSequence==cursor&&MatchReplay.Rebuild(recovered).StateVersion==cursor,"independent room durable replay reconstructs exact cursor after hosted report");
            var read=await Request(terminal,HttpMethod.Get,owner);
            var repeat=await Request(terminal,HttpMethod.Post,owner);
            using(var result=JsonDocument.Parse(read.Body))
                assert(read.Code==200&&repeat.Code==200&&read.NoStore&&repeat.NoStore&&
                    result.RootElement.GetProperty("status").GetString()=="ready"&&result.RootElement.GetProperty("summaries").GetArrayLength()>0&&
                    (await Request(terminal,HttpMethod.Get,foreign)).Code==404,
                    "hosted worker produces owner-only completed report and idempotent request");
            // Exact response from the authenticated hosted route, consumed by
            // the same pure DTO and display policy that Unity calls.
            long terminalVersion;
            using (var seq=new NpgsqlCommand("SELECT audit_sequence FROM recorded_matches WHERE id=@m",db))
            {
                seq.Parameters.AddWithValue("m",terminal);
                terminalVersion=(long)(await seq.ExecuteScalarAsync(ct))!;
            }
            assert(Hokmnameh.Unity.RealtimeEnvelope.TryCoachReportJson(read.Body),"actual authenticated coach wire complete pre-deserialization");
            // Modify real hosted JSON without depending on property order.
            string Without(string name)
            {
                var root=System.Text.Json.Nodes.JsonNode.Parse(read.Body)!;
                var row=root["summaries"]!.AsArray()[0]!.AsObject();
                if(name=="selectedValue")row["quality"]!["coach"]!.AsObject().Remove(name);
                else if(name=="lower")row["quality"]!["headroom"]!.AsObject().Remove(name);
                else row.Remove(name);
                return root.ToJsonString();
            }
            foreach(var field in new[]{"kind","chosenEstimate","selectedValue","lower"})
                assert(!Hokmnameh.Unity.RealtimeEnvelope.TryCoachReportJson(Without(field)),"coach missing "+field+" denied before default values");
            var duplicateJson=read.Body.Replace("\"selectedValue\":","\"selectedValue\":0,\"SelectedValue\":");
            assert(!Hokmnameh.Unity.RealtimeEnvelope.TryCoachReportJson(duplicateJson),"ambiguous nested choice property rejected");
            var waitingJson=JsonSerializer.Serialize(new{modelVersion="classic-seat-coach-report-v3",observationVersion="hokmnameh-decision-observation-v2",
                status="pending",expiresAt=DateTimeOffset.UtcNow.AddMinutes(5),observed=(int?)null,inspected=(int?)null,summaries=(object?)null},jsonOptions);
            assert(Hokmnameh.Unity.RealtimeEnvelope.TryCoachReportJson(waitingJson),"canonical pending null payload accepted");
            Console.WriteLine("PASS: S11-W03-T02 actual hosted coach wire requires complete nested choices and intervals before defaulting parser");
            assert(Hokmnameh.Unity.CoachPresentation.TryPersianMetric("12.5% – 100.0%",out var faRange)&&faRange=="۱۲٫۵٪ – ۱۰۰٫۰٪"&&
                Hokmnameh.Unity.LegacyPersianVisual.TryShape(faRange,out var visualRange)&&visualRange==faRange,
                "S11 localized numeric interval retains bound order and exact decimal/percent glyphs");
            assert(Hokmnameh.Unity.CoachPresentation.TryPersianMetric("2 / 8",out var faPager)&&faPager=="۲ / ۸"&&
                Hokmnameh.Unity.CoachPresentation.TryPersianMetric("0.0",out var faZero)&&faZero=="۰٫۰", "S11 localized pager and genuine zero");
            assert(!Hokmnameh.Unity.CoachPresentation.TryPersianMetric("NaN",out _)&&
                !Hokmnameh.Unity.CoachPresentation.TryPersianMetric("1\u202e2",out _)&&
                !Hokmnameh.Unity.CoachPresentation.TryPersianMetric(" 1",out _)&&
                !Hokmnameh.Unity.CoachPresentation.TryPersianMetric(new string('1',33),out _),
                "S11 invalid numeric presentation is not shaped");
            Console.WriteLine("PASS: S11-W03-T02 localized coach metrics preserve interval order, pager and zero");
            var ui=JsonSerializer.Deserialize<Hokmnameh.Unity.CoachReport>(read.Body,jsonOptions);
            assert(ui is not null&&ui.IsValid(terminalVersion,DateTimeOffset.UtcNow)&&ui.status=="ready"&&ui.summaries.Length>0,
                "S11-W03-T02 actual hosted coach V3 HTTP maps to exact Unity wire");
            var stamp=ui!.Expiry;
            var at=stamp.AddMinutes(-1);
            var utcVariants=new[]{
                stamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz",System.Globalization.CultureInfo.InvariantCulture),
                stamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",System.Globalization.CultureInfo.InvariantCulture),
                stamp.ToString("yyyy-MM-dd'T'HH:mm:sszzz",System.Globalization.CultureInfo.InvariantCulture),
                stamp.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",System.Globalization.CultureInfo.InvariantCulture)};
            foreach(string validExpiry in utcVariants)
            {
                var value=JsonSerializer.Deserialize<Hokmnameh.Unity.CoachReport>(read.Body,jsonOptions)!;
                value.expiresAt=validExpiry;
                assert(value.IsValid(terminalVersion,at)&&value.Expiry.Offset==TimeSpan.Zero&&
                    value.Expiry<=stamp&&stamp-value.Expiry<TimeSpan.FromSeconds(1),
                    "explicit uppercase UTC timestamp with optional fractional seconds remains valid");
            }
            foreach(string malformedExpiry in new[]{
                stamp.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),
                stamp.ToString("yyyy-MM-dd'T'HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture),
                stamp.ToOffset(TimeSpan.FromHours(2)).ToString("yyyy-MM-dd'T'HH:mm:sszzz",System.Globalization.CultureInfo.InvariantCulture),
                stamp.ToString("yyyy-MM-dd HH:mm:ss'Z'",System.Globalization.CultureInfo.InvariantCulture),
                " "+utcVariants[0],utcVariants[0]+" ",utcVariants[3].Replace("Z","z")})
            {
                var value=JsonSerializer.Deserialize<Hokmnameh.Unity.CoachReport>(read.Body,jsonOptions)!;
                assert(value.IsValid(terminalVersion,at),"valid actual report initializes validated expiry");
                value.expiresAt=malformedExpiry;
                assert(!value.IsValid(terminalVersion,at)&&value.Expiry==default,
                    "ambiguous or noncanonical expiry cannot retain previously valid cache time");
            }
            var invalidPayload=JsonSerializer.Deserialize<Hokmnameh.Unity.CoachReport>(read.Body,jsonOptions)!;
            assert(invalidPayload.IsValid(terminalVersion,at),"actual report validates before mutation");
            invalidPayload.status="unknown";
            assert(!invalidPayload.IsValid(terminalVersion,at)&&invalidPayload.Expiry==default&&
                !ui.IsValid(terminalVersion,DateTimeOffset.MaxValue),"invalid entire payload and extreme wall time fail closed without stale expiry");
            assert(ui.IsValid(terminalVersion,at),"actual report can be freshly validated");
            Console.WriteLine("PASS: S11-W03-T02 coach expiry requires explicit canonical UTC and complete validated report; isolated HTTP projection");
            // Anchor the exact validated hosted report expiry to a monotonic
            // duration; the wall clock can never revive the same cached payload.
            var lifetime=new Hokmnameh.Unity.CoachReportLifetime();
            var received=ui!.Expiry.AddSeconds(-10);
            assert(lifetime.Start(received,100,ui.Expiry)&&
                lifetime.Current(received.AddSeconds(1),101)&&
                lifetime.Current(received.AddDays(-1),109.99)&&
                !lifetime.Current(received.AddDays(-1),110)&&
                !lifetime.Current(received,105),
                "cached coach report expires at exact monotonic boundary despite wall rollback and remains retired");
            assert(lifetime.Start(received,100,ui.Expiry)&&!lifetime.Current(ui.Expiry,101)&&
                !lifetime.Current(received,102),"wall expiry independently retires cache and cannot be undone by clock rollback");
            assert(lifetime.Start(received,100,ui.Expiry)&&lifetime.Current(received,101)&&
                !lifetime.Current(received,100.5)&&!lifetime.Current(received,102),
                "backwards monotonic observation permanently retires cache");
            assert(!lifetime.Start(received,double.NaN,ui.Expiry)&&!lifetime.Start(received,double.MaxValue,ui.Expiry)&&
                !lifetime.Start(ui.Expiry,100,ui.Expiry)&&!lifetime.Start(received,100,received.AddDays(9)),
                "invalid, overflowing, already expired and excessive lifetime starts rejected");
            assert(lifetime.Start(received,100,ui.Expiry),"fresh validated response may establish its own lease");
            lifetime.Reset();assert(!lifetime.Current(received,100),"authority/cache reset retires the report");
            Console.WriteLine("PASS: S11-W03-T02 cached coach expiry is monotonic and non-revivable; isolated hosted report fixture");
            foreach(var row in ui!.summaries)
            {
                assert(Hokmnameh.Unity.CoachPresentation.TryChoice(row,out var selected,out var best,out var tip)&&
                    selected>=0&&best>=0&&tip is >=1 and <=5&&
                    Hokmnameh.Unity.CoachPresentation.Range(row.chosenLower,row.chosenUpper).Contains("%")&&
                    Hokmnameh.Unity.CoachPresentation.Inconclusive(row)==(row.quality.headroom.estimate>0&&row.quality.headroom.lower<=0),
                    "S11-W03-T02 own choice, model choice, tip and bounded uncertainty display from actual report");
            }
            int finished=(int)GamePhase.Finished;
            assert(Hokmnameh.Unity.CoachPresentation.FinishedScope("free",true,finished,finished,0,0,terminalVersion,terminalVersion,false)&&
                !Hokmnameh.Unity.CoachPresentation.FinishedScope("ranked",true,finished,finished,0,0,terminalVersion,terminalVersion,false)&&
                !Hokmnameh.Unity.CoachPresentation.FinishedScope("free",true,finished,finished,0,1,terminalVersion,terminalVersion,false)&&
                !Hokmnameh.Unity.CoachPresentation.FinishedScope("free",true,finished,finished,0,0,terminalVersion,terminalVersion-1,false)&&
                !Hokmnameh.Unity.CoachPresentation.FinishedScope("free",true,finished,finished,0,0,terminalVersion,terminalVersion,true),
                "S11-W03-T02 terminal-only same-seat fresh-cursor learning policy");
            // Compare the actual validated rows, never mix round and match horizons.
            foreach(int kind in new[]{0,1})
            {
                var gaps=ui.summaries.Where(x=>x.kind==kind&&x.quality!=null).Select(x=>x.quality.headroom.estimate).ToArray();
                bool compared=Hokmnameh.Unity.CoachPresentation.TryCompare(ui,kind,out var early,out var late);
                assert(compared==(gaps.Length>=4)&&(!compared||(Math.Abs(early-gaps.Take(gaps.Length/2).Average())<1e-10&&
                    Math.Abs(late-gaps.Skip(gaps.Length/2).Average())<1e-10)),
                    "S11-W03-T02 matched-horizon progress comparison with at least two observations per half");
            }
            var invalid=JsonSerializer.Deserialize<Hokmnameh.Unity.CoachReport>(read.Body,jsonOptions)!;
            invalid.summaries[0].quality.coach.selectedValue=99;
            assert(!invalid.IsValid(terminalVersion,DateTimeOffset.UtcNow)&&!ui.IsValid(0,DateTimeOffset.UtcNow)&&
                !ui.IsValid(terminalVersion,DateTimeOffset.UtcNow.AddDays(9)),
                "S11-W03-T02 malformed own choice, cursor and expired report fail closed");
            using(var count=new NpgsqlCommand("SELECT count(*) FROM decision_report_jobs_v1 WHERE match_id=@m AND owner_id=@a AND model_version=@v",db))
            {
                count.Parameters.AddWithValue("m",terminal);count.Parameters.AddWithValue("a",accounts[0]);count.Parameters.AddWithValue("v",DecisionReportStore.CoachModel);
                assert((long)(await count.ExecuteScalarAsync(ct))! == 1,"hosted report request is durable and unique");
            }
            // Guard against a gross synchronous stall, not an asserted SLA.
            assert(during.Max()<5000,"no independent turn stalls for five seconds under one isolated report");
            Console.WriteLine(FormattableString.Invariant($"PASS: S11-W03-T01 real hosted report worker, HTTP ACL and durable turns baseline_n={baseline.Count} baseline_p95_ms={P95(baseline):F2} overlapping_n={during.Count} overlapping_p95_ms={P95(during):F2} worker_ms={watch.Elapsed.TotalMilliseconds:F0} isolated=true"));
        }
        finally{await app.StopAsync(CancellationToken.None);}
    }
}
