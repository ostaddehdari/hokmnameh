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

internal static class LobbyAccountHttpSmoke
{
    // Fixed, otherwise unused quarter isolates the global season registry from other CI scenarios.
    private sealed class FixtureClock(DateTimeOffset now):TimeProvider { public override DateTimeOffset GetUtcNow()=>now; }
    private static readonly DateTimeOffset SnapshotNow=new(2084,6,12,1,2,3,TimeSpan.Zero);
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));var ct=timeout.Token;
        const string route="/hokmnameh/api/v1/lobby/me";
        WebApplication Build(string env,bool enabled)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:LobbySnapshot:Enabled"]=enabled.ToString()});
            b.Services.AddSingleton<AuthService>();b.Services.AddSingleton<TimeProvider>(new FixtureClock(SnapshotNow));
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>
            {l.PermitLimit=40;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseRateLimiter();
            app.MapGroup("/hokmnameh").MapDevelopmentLobbySnapshot(app);return app;
        }
        foreach(var (environment,enabled) in new[]{("Production",true),("Development",false)})
        {
            await using var disabled=Build(environment,enabled);await disabled.StartAsync(ct);
            try{using var http=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};
                using var result=await http.GetAsync(route,ct);assert((int)result.StatusCode==404,"lobby snapshot pilot default off and production absent");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using var host=Build("Development",true);await host.StartAsync(ct);
        try
        {
            var auth=host.Services.GetRequiredService<AuthService>();
            var a=await auth.CreateGuestAsync(ct);var b=await auth.CreateGuestAsync(ct);
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            async Task<(int Code,bool NoStore,string Body)> Read(GuestIdentity? identity,string query="")
            {
                using var request=new HttpRequestMessage(HttpMethod.Get,route+query);
                if(identity!=null)request.Headers.Authorization=new("Bearer",identity.AccessToken);
                using var res=await http.SendAsync(request,ct);
                return ((int)res.StatusCode,res.Headers.CacheControl?.NoStore==true,await res.Content.ReadAsStringAsync(ct));
            }
            assert((await Read(null)).Code==401,"lobby snapshot requires authenticated account");
            var options=new JsonSerializerOptions{IncludeFields=true};
            LobbyAccountSample Decode(string json)=>JsonSerializer.Deserialize<LobbyAccountSample>(json,options)??throw new Exception("lobby snapshot wire");
            var unknown=await Read(a,"?accountId="+b.AccountId);
            var before=Decode(unknown.Body);
            assert(unknown.Code==200&&unknown.NoStore&&before.ValidFor(a.AccountId)&&!before.hasCoins&&!before.hasDiamonds&&
                !before.hasCups&&!before.hasMissions&&before.lucky is {hasCycle:false,hasPool:false}&&before.level>=1&&!unknown.Body.Contains(b.AccountId.ToString("D"),StringComparison.OrdinalIgnoreCase),
                "own-account query spoof ignored; unknown balance/ladder/mission not fabricated");
            var ledger=new PostgresWalletLedger(cs);
            assert((await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedGrant(Guid.NewGuid(),a.AccountId,WalletCurrency.Soft,10,"lobby-fixture"),ct)).Decision==WalletLedgerWriteDecision.Append&&
                (await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedDebit(Guid.NewGuid(),a.AccountId,WalletCurrency.Soft,10,"lobby-fixture"),ct)).Decision==WalletLedgerWriteDecision.Append&&
                (await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedGrant(Guid.NewGuid(),a.AccountId,WalletCurrency.Hard,7,"lobby-fixture"),ct)).Decision==WalletLedgerWriteDecision.Append,
                "fixture game ledger genuine zero soft and independent hard");
            var season=RankedSeasonPolicy.WindowContaining(SnapshotNow);
            var prior=RankedSeasonPolicy.WindowContaining(season.StartsAt.AddSeconds(-1));
            await using var db=new NpgsqlConnection(cs);await db.OpenAsync(ct);
            foreach(var window in new[]{season,prior})
            {
                await using var cmd=new NpgsqlCommand("""
                    INSERT INTO ranked_rating_seasons_v1(season_id,starts_at,ends_before,policy_version)
                    VALUES(@season,@start,@end,'lobby-fixture') ON CONFLICT DO NOTHING;
                    INSERT INTO ranked_rating_ladders_v1(season_id,account_id,cups) VALUES(@season,@a,@cups)
                    """,db);
                cmd.Parameters.AddWithValue("season",window.Id);cmd.Parameters.AddWithValue("start",window.StartsAt);
                cmd.Parameters.AddWithValue("end",window.EndsBefore);cmd.Parameters.AddWithValue("a",a.AccountId);
                cmd.Parameters.AddWithValue("cups",window.Id==season.Id?42:999);await cmd.ExecuteNonQueryAsync(ct);
            }
            await using(var cmd=new NpgsqlCommand("""
                UPDATE player_league_v1 SET league_id='bronze',version=version+1 WHERE account_id=@a;
                UPDATE player_profiles_v1 SET avatar_id='avatar-03',version=version+1 WHERE account_id=@a;
                UPDATE player_reputation_v1 SET score=17,version=version+1 WHERE account_id=@a;
                """,db))
            {cmd.Parameters.AddWithValue("a",a.AccountId);await cmd.ExecuteNonQueryAsync(ct);}
            // Isolated synthetic status rows; the separate LuckyCardPostgresSmoke
            // validates trusted charges and real atomic claims on the real current day.
            var luckyStore=new PostgresLuckyCardStore(cs);
            var cosmetic=new PostgresCosmeticInventory(cs);
            const string revision="lobby-lucky-fixture",item="lobby-fixture-table";
            assert(await cosmetic.RegisterAsync(revision,new(item,"table","fixture-art",false,null,null),ct)==CosmeticWrite.Appended,
                "isolated lobby cosmetic fixture");
            var pool=new LuckyPoolDefinition(Guid.NewGuid(),new DateTimeOffset(SnapshotNow.UtcDateTime.Date,TimeSpan.Zero),revision,item,"table",5);
            assert(await luckyStore.RegisterPoolAsync(pool,ct)==CosmeticWrite.Appended,"register separate fixture daily pool");
            await using(var cmd=new NpgsqlCommand("""
                INSERT INTO lucky_card_cycles_v1(cycle_id,account_id,policy_version,required_charges,charged,ready_at)
                VALUES(@cycle,@a,'lobby-fixture',2,2,@ready)
                """,db))
            {cmd.Parameters.AddWithValue("cycle",Guid.NewGuid());cmd.Parameters.AddWithValue("a",a.AccountId);
                cmd.Parameters.AddWithValue("ready",SnapshotNow.AddMinutes(-1));await cmd.ExecuteNonQueryAsync(ct);}
            var received=await Read(a);var sample=Decode(received.Body);
            assert(received.Code==200&&received.NoStore&&sample.ValidFor(a.AccountId)&&sample.hasCups&&sample.cups==42&&
                sample.leagueId=="bronze"&&sample.hasCoins&&sample.coins==0&&sample.hasDiamonds&&sample.diamonds==7&&
                !sample.hasMissions&&sample.lucky is {hasCycle:true,charged:2,required:2,hasPool:true,capacity:5,remaining:5}&&
                LobbyLuckyPresentation.Valid(sample.lucky)&&sample.avatarId=="avatar-03"&&sample.hasReputation&&sample.reputation==17,
                "real loopback PostgreSQL current quarter, persisted league, true zero and own profile metrics");
            assert(LobbyAccountPresentation.Metrics(sample,false).SequenceEqual(new[]{"42","bronze","0","7",LobbyPresentationPolicy.UnknownValue}),
                "actual wire DTO drives independent lobby metrics");
            assert(LobbyLuckyPresentation.Lines(sample,false).SequenceEqual(new[]{"Charge: 2 / 2","table / lobby-fixture-table · 24 h","Pool: 5 / 5 · no draw"}),
                "read-only lucky card shows exact charge, item kind and fixed capacity rather than fake odds");
            var other=Decode((await Read(b,"?accountId="+a.AccountId)).Body);
            assert(other.ValidFor(b.AccountId)&&!other.hasCoins&&!other.hasDiamonds&&!other.hasCups&&other.lucky is {hasCycle:false,hasPool:true}&&other.avatarId!="avatar-03"&&
                (await ledger.ReadAuthorizedAsync(b.AccountId,ct)).Count==0,"other account cannot read or initialize peer wallet or ladder");
            using var post=await http.PostAsJsonAsync(route,new{accountId=a.AccountId},ct);
            assert((int)post.StatusCode==405,"no lobby snapshot mutation route");
            Console.WriteLine("PASS: authenticated own lobby snapshot, current quarter, ledger-backed zero, separate badges and no peer writes");
        }
        finally{await host.StopAsync(CancellationToken.None);}
    }
}
